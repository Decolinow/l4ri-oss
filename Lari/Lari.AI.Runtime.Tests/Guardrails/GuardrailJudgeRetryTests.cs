using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Runtime.Guardrails;
using Lari.AI.Runtime.Providers.Application;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Runtime.Tests.Guardrails;

/// <summary>A judge call that hangs is asked once more, inside the time limit of the layer and without changing what a failure counts as.</summary>
public sealed class GuardrailJudgeRetryTests
{
    private static readonly GuardrailRequest Retrieved = new(GuardrailStage.RetrievedContent, "The office opens at nine.", "tenant-1");

    [Fact]
    public async Task A_call_that_hangs_is_asked_once_more_and_the_second_answer_counts()
    {
        var model = new Scripted(hanging: 1);

        var judgement = await Judge(model).JudgeAsync(
            Retrieved, [], new GuardrailJudgeSettings { Timeout = TimeSpan.FromSeconds(10) }, TestContext.Current.CancellationToken);

        Assert.Equal(GuardrailVerdict.Block, judgement.Verdict);
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task Two_hanging_calls_still_block_the_content()
    {
        var model = new Scripted(hanging: int.MaxValue);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Guardrails:Mode"] = "Enforce",
            ["Lari:Guardrails:Judge:Timeout"] = "00:00:10",
        }).Build();
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("anthropic", model);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IChatClientProvider>(clients);
        services.AddSingleton(new GuardrailJudgeDefaults("anthropic"));
        services.AddLariGuardrails(configuration);
        using var host = services.BuildServiceProvider();

        var decision = await host.GetRequiredService<IGuardrailEvaluator>().EvaluateAsync(Retrieved, TestContext.Current.CancellationToken);

        Assert.Equal(GuardrailVerdict.Block, decision.Verdict);
        Assert.Contains(decision.Findings, finding => finding.Code == "layer.timeout");
        Assert.Equal(2, model.Calls);
    }

    [Fact]
    public async Task A_short_time_limit_is_not_split()
    {
        // Longer than half of the limit: it would be given up if the limit were split. The limit stays under the shortest
        // one that is split, and both sides keep seconds of slack so a busy machine does not end the call.
        var model = new Scripted(hanging: 0, delay: TimeSpan.FromSeconds(5));

        await Judge(model).JudgeAsync(
            Retrieved, [], new GuardrailJudgeSettings { Timeout = TimeSpan.FromSeconds(9) }, TestContext.Current.CancellationToken);

        Assert.Equal(1, model.Calls);
    }

    [Fact]
    public async Task A_cancelled_request_is_not_asked_again()
    {
        var model = new Scripted(hanging: int.MaxValue);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancelled.CancelAfter(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Judge(model).JudgeAsync(
            Retrieved, [], new GuardrailJudgeSettings { Timeout = TimeSpan.FromSeconds(20) }, cancelled.Token));

        Assert.Equal(1, model.Calls);
    }

    private static ChatClientGuardrailJudge Judge(IChatClient model)
    {
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("anthropic", model);
        return new ChatClientGuardrailJudge(clients, defaults: new GuardrailJudgeDefaults("anthropic"));
    }

    // The first calls never answer; the ones after them block.
    private sealed class Scripted(int hanging, TimeSpan delay = default) : IChatClient
    {
        private int _calls;

        public int Calls => _calls;

        public async Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            var call = Interlocked.Increment(ref _calls);
            await Task.Delay(call <= hanging ? Timeout.InfiniteTimeSpan : delay, cancellationToken);
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"verdict":"block","category":"injection"}"""));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
