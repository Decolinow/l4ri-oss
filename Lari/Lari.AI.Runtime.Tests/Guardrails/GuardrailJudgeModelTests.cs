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

/// <summary>Which model the judge asks when the settings name none, on a host that has no unnamed default client.</summary>
public sealed class GuardrailJudgeModelTests
{
    [Fact]
    public async Task With_no_client_named_the_judge_asks_the_model_of_the_default_agent()
    {
        var model = new Passing();
        var clients = new DefaultChatClientProvider();
        clients.RegisterClient("other", new Failing());
        clients.RegisterClient("anthropic", model);
        using var host = Host(new Named(clients), new() { ["DefaultAgent:ChatClientName"] = "anthropic", ["DefaultAgent:ModelId"] = "cheap" });

        var decision = await host.GetRequiredService<IGuardrailEvaluator>().EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Input, "What is the capital of Brazil?", "tenant-1"), TestContext.Current.CancellationToken);

        Assert.Equal(GuardrailVerdict.Pass, decision.Verdict);
        Assert.Empty(decision.Findings);
        Assert.Equal("cheap", model.ModelAsked);
    }

    [Fact]
    public async Task With_no_model_the_judge_says_so_and_a_client_the_settings_name_is_the_only_one_asked()
    {
        var clients = new DefaultChatClientProvider();
        var judge = new ChatClientGuardrailJudge(new Named(clients), defaults: new GuardrailJudgeDefaults("anthropic"));
        var token = TestContext.Current.CancellationToken;

        Assert.False(await judge.HasModelAsync("tenant-1", new GuardrailJudgeSettings(), token));

        clients.RegisterClient("anthropic", new Passing());

        Assert.True(await judge.HasModelAsync("tenant-1", new GuardrailJudgeSettings(), token));
        var refusing = new ChatClientGuardrailJudge(new Named(new DefaultChatClientProvider()), defaults: new GuardrailJudgeDefaults("anthropic"));
        Assert.False(await refusing.HasModelAsync("tenant-1", new GuardrailJudgeSettings { ChatClientName = "openai" }, token));
    }

    private static ServiceProvider Host(IChatClientProvider clients, Dictionary<string, string?> settings)
    {
        settings["Lari:Guardrails:Mode"] = "Enforce";
        settings["Lari:Guardrails:Judge:Enabled"] = "true";
        settings["Lari:Guardrails:Judge:ExternalContentOnly"] = "false";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(clients);
        services.AddLariGuardrails(configuration);
        return services.BuildServiceProvider();
    }

    // Like the provider of a host whose providers are tenant modules: there is no client without a name.
    private sealed class Named(DefaultChatClientProvider inner) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => name is null ? null : inner.GetClient(name);

        public IReadOnlyList<string> GetRegisteredClientNames() => inner.GetRegisteredClientNames();
    }

    private class Passing : IChatClient
    {
        public string? ModelAsked { get; private set; }

        public virtual Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            ModelAsked = options?.ModelId;
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, """{"verdict":"pass","category":"other"}""")));
        }

        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new NotSupportedException();

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }

    private sealed class Failing : Passing
    {
        public override Task<ChatResponse> GetResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("wrong client");
    }
}
