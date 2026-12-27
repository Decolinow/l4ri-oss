using System.Net;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Runtime.Tests.Providers;

/// <summary>An embedding call that failed because the provider could not serve it now is repeated; a refusal of the request is not.</summary>
public sealed class RetryingEmbeddingGeneratorTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private sealed class ScriptedGenerator(params Exception?[] outcomes) : IEmbeddingGenerator<string, Embedding<float>>
    {
        public int Calls { get; private set; }

        public EmbeddingGeneratorMetadata Metadata => new("scripted");

        public Task<GeneratedEmbeddings<Embedding<float>>> GenerateAsync(
            IEnumerable<string> values, EmbeddingGenerationOptions? options = null, CancellationToken cancellationToken = default)
        {
            var outcome = Calls < outcomes.Length ? outcomes[Calls] : null;
            Calls++;
            if (outcome is not null)
            {
                throw outcome;
            }

            return Task.FromResult(new GeneratedEmbeddings<Embedding<float>>(values.Select(_ => new Embedding<float>(new float[] { 1f })).ToList()));
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => serviceType.IsInstanceOfType(this) ? this : null;

        public void Dispose()
        {
        }
    }

    private static (RetryingEmbeddingGenerator Generator, List<TimeSpan> Waits) Create(ScriptedGenerator inner, int retries = 2)
    {
        var waits = new List<TimeSpan>();
        var generator = new RetryingEmbeddingGenerator(inner, retries, TimeSpan.FromSeconds(1), (wait, _) =>
        {
            waits.Add(wait);
            return Task.CompletedTask;
        });
        return (generator, waits);
    }

    [Fact]
    public async Task ATransientFailure_IsRepeatedWithGrowingWaits_UntilTheCallWorks()
    {
        var inner = new ScriptedGenerator(
            new HttpRequestException("busy", null, HttpStatusCode.ServiceUnavailable),
            new LariException(LariErrorCategory.RateLimited, "slow down"),
            null);
        var (generator, waits) = Create(inner);

        var result = await generator.GenerateAsync(["a", "b"], cancellationToken: Ct);

        Assert.Equal(2, result.Count);
        Assert.Equal(3, inner.Calls);
        Assert.Equal(2, waits.Count);
        Assert.InRange(waits[0], TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1.25));
        Assert.InRange(waits[1], TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(2.5));
    }

    [Fact]
    public async Task AfterTheLastRepeat_TheLastErrorSurfaces()
    {
        var inner = new ScriptedGenerator(
            new LariException(LariErrorCategory.ModelUnavailable, "down"),
            new LariException(LariErrorCategory.ModelUnavailable, "down"),
            new LariException(LariErrorCategory.ModelUnavailable, "still down"));
        var (generator, _) = Create(inner);

        var error = await Assert.ThrowsAsync<LariException>(() => generator.GenerateAsync(["a"], cancellationToken: Ct));

        Assert.Equal("still down", error.Message);
        Assert.Equal(3, inner.Calls);
    }

    [Theory]
    [InlineData(LariErrorCategory.InvalidRequest)]
    [InlineData(LariErrorCategory.Unauthorized)]
    [InlineData(LariErrorCategory.ProviderQuotaExceeded)]
    [InlineData(LariErrorCategory.BudgetExceeded)]
    public async Task ARefusalOfTheRequestOrAnExhaustedQuota_IsNotRepeated(LariErrorCategory category)
    {
        var inner = new ScriptedGenerator(new LariException(category, "no"));
        var (generator, waits) = Create(inner);

        await Assert.ThrowsAsync<LariException>(() => generator.GenerateAsync(["a"], cancellationToken: Ct));

        Assert.Equal(1, inner.Calls);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task AProviderThatAsksForALongWait_IsNotCalledAgain()
    {
        var inner = new ScriptedGenerator(new LariException(LariErrorCategory.RateLimited, "later") { RetryAfter = TimeSpan.FromMinutes(10) });
        var (generator, waits) = Create(inner);

        await Assert.ThrowsAsync<LariException>(() => generator.GenerateAsync(["a"], cancellationToken: Ct));

        Assert.Equal(1, inner.Calls);
        Assert.Empty(waits);
    }

    [Fact]
    public async Task TheWaitAProviderAsksFor_IsObeyedWhenLongerThanTheBackoff()
    {
        var inner = new ScriptedGenerator(new LariException(LariErrorCategory.RateLimited, "later") { RetryAfter = TimeSpan.FromSeconds(20) }, null);
        var (generator, waits) = Create(inner);

        await generator.GenerateAsync(["a"], cancellationToken: Ct);

        Assert.InRange(Assert.Single(waits), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(25));
    }

    [Fact]
    public async Task ACancelledCall_IsNeverRepeated()
    {
        using var cancelled = new CancellationTokenSource();
        await cancelled.CancelAsync();
        var inner = new ScriptedGenerator(new TaskCanceledException("cancelled"));
        var (generator, _) = Create(inner);

        await Assert.ThrowsAsync<TaskCanceledException>(() => generator.GenerateAsync(["a"], cancellationToken: cancelled.Token));

        Assert.Equal(1, inner.Calls);
    }

    [Fact]
    public async Task ATimeoutOfTheHttpClient_IsRepeated()
    {
        var inner = new ScriptedGenerator(new TaskCanceledException("timed out", new TimeoutException()), null);
        var (generator, _) = Create(inner);

        await generator.GenerateAsync(["a"], cancellationToken: Ct);

        Assert.Equal(2, inner.Calls);
    }

    [Fact]
    public async Task ALazyInput_IsReadOnceAndSentAgainInFull()
    {
        var inner = new ScriptedGenerator(new HttpRequestException("reset"), null);
        var (generator, _) = Create(inner);

        var result = await generator.GenerateAsync(Enumerable.Range(0, 3).Select(i => i.ToString()), cancellationToken: Ct);

        Assert.Equal(3, result.Count);
    }
}
