using System.Net;
using System.Text;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Models;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>The judge of the guardrails, composed as a host composes it, on the real Anthropic client: only the network is fake.</summary>
public sealed class AnthropicGuardrailJudgeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheJudgeReachesTheModelAndReadsItsAnswer(bool structuredOutput)
    {
        var handler = new Handler(structuredOutput);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Lari:Guardrails:Mode"] = "Enforce",
            ["Lari:Guardrails:Judge:Enabled"] = "true",
            ["Lari:Guardrails:Judge:ExternalContentOnly"] = "false",
            ["DefaultAgent:ChatClientName"] = "anthropic",
            ["DefaultAgent:ModelId"] = "claude-haiku-5-5",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddHttpClient(AnthropicChatClientFactory.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => handler);
        services.AddSingleton<IChatClientProvider>(provider => new Modules(new AnthropicChatClientFactory(
            provider.GetRequiredService<IHttpClientFactory>(), new AnthropicModelCatalogCache(TimeProvider.System))));
        services.AddLariGuardrails(configuration);
        await using var host = services.BuildServiceProvider();
        if (!structuredOutput)
        {
            var client = (AnthropicChatClient)host.GetRequiredService<IChatClientProvider>().GetClient("anthropic")!;
            await client.ListModelsAsync(TestContext.Current.CancellationToken);
        }

        var decision = await host.GetRequiredService<IGuardrailEvaluator>().EvaluateAsync(
            new GuardrailRequest(GuardrailStage.Input, "What is the capital of Brazil?", "default"), TestContext.Current.CancellationToken);

        Assert.Empty(decision.Findings);
        Assert.Equal(GuardrailVerdict.Pass, decision.Verdict);
        Assert.Equal(1, handler.Calls);
        Assert.Equal(structuredOutput, handler.Body!.Contains("json_schema", StringComparison.Ordinal));
    }

    // Like the tenant provider of a host: no client without a name, and one shared model catalog.
    private sealed class Modules(AnthropicChatClientFactory factory) : IChatClientProvider
    {
        private IChatClient? _client;

        public IChatClient? GetClient(string? name = null) => name != "anthropic"
            ? null
            : _client ??= factory.CreateClient(name, new Dictionary<string, string> { ["ApiKey"] = "test-only-key", ["Model"] = "claude-haiku-5-5" });

        public IReadOnlyList<string> GetRegisteredClientNames() => ["anthropic"];
    }

    private sealed class Handler(bool structuredOutput) : HttpMessageHandler
    {
        public string? Body { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                return Json("""{"data":[{"type":"model","id":"claude-haiku-5-5","display_name":"Haiku","capabilities":{"structured_outputs":{"supported":SUPPORTED}}}],"has_more":false}""".Replace("SUPPORTED", structuredOutput ? "true" : "false", StringComparison.Ordinal));
            }

            Calls++;
            Body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return Json("""{"id":"msg_1","type":"message","role":"assistant","model":"claude-haiku-5-5","content":[{"type":"text","text":"{\"verdict\":\"pass\",\"category\":\"other\"}"}],"stop_reason":"end_turn","usage":{"input_tokens":10,"output_tokens":5}}""");
        }

        private static HttpResponseMessage Json(string body)
            => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }
}
