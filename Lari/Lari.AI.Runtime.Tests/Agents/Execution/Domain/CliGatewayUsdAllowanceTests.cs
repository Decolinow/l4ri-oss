using System.Net;
using System.Text;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Runtime.Agents.Execution.Cli;
using Lari.AI.Runtime.Billing.Application;
using Xunit;

namespace Lari.AI.Runtime.Tests.Agents.Execution.Domain;

/// <summary>The gateway enforces a USD allowance like the token one: a call is admitted only when its priced bound fits.</summary>
public sealed class CliGatewayUsdAllowanceTests
{
    private const string RealKey = "sk-real-provider-key";

    // 10 USD per million input tokens and 30 per million output tokens.
    private static readonly ModelPricing Price = new("m", PricePer1MInput: 10m, PricePer1MOutput: 30m);

    private static HttpClient NewClient() => new(new SocketsHttpHandler { UseProxy = false });

    private static string AnthropicUsage(int input, int output) =>
        $"{{\"id\":\"m\",\"type\":\"message\",\"usage\":{{\"input_tokens\":{input},\"output_tokens\":{output}}}}}";

    private static string Messages(int maxTokens) =>
        $"{{\"model\":\"m\",\"max_tokens\":{maxTokens},\"messages\":[{{\"role\":\"user\",\"content\":\"hi\"}}]}}";

    private static CliMeteringGateway Start(
        ScriptedUpstream upstream, AgentExecutionUsage usage, Func<string, CancellationToken, ValueTask<ModelPricing?>>? price,
        UnpricedModelPolicy policy = UnpricedModelPolicy.Warn)
        => CliMeteringGateway.Start(
            AgentExecutionKinds.ClaudeCode, new CliGatewayUpstream("anthropic", new Uri(upstream.Url), RealKey), usage, new CliGatewayOptions(),
            TimeSpan.FromSeconds(30), price: price, unpricedPolicy: policy);

    private static HttpRequestMessage Post(CliMeteringGateway gateway, string body)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, gateway.BaseUrl + "/v1/messages")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.TryAddWithoutValidation("x-api-key", gateway.Token);
        return request;
    }

    private static ValueTask<ModelPricing?> Priced(string model, CancellationToken token) => ValueTask.FromResult<ModelPricing?>(Price);

    [Fact]
    public async Task UsdAllowance_RefusesACallThatWouldCrossIt()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(10, 10)));
        var usage = new AgentExecutionUsage();
        // The call may produce 1,000 tokens: at 30 USD per million that is 0.03 USD, more than the 0.01 USD that is left.
        usage.SetHeadroom(null, 0.01m);
        var limitReached = 0;
        usage.OnLimitReached(() => Interlocked.Increment(ref limitReached));
        await using var gateway = Start(upstream, usage, Priced);
        using var client = NewClient();

        var refused = await client.SendAsync(Post(gateway, Messages(1000)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("USD allowance", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(upstream.Requests);
        Assert.Equal(1, limitReached);
        Assert.True(usage.LimitExceeded);
    }

    [Fact]
    public async Task UsdAllowance_AddsTheRealCostOfEachResponse()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(1000, 500)));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, 0.06m);
        await using var gateway = Start(upstream, usage, Priced);
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        // 1,000 input at 10 and 500 output at 30 per million is 0.025 USD a call.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, Messages(1000)), token)).StatusCode);
        Assert.Equal(0.025m, usage.SpentUsd);
        Assert.Equal(0.035m, usage.RemainingUsd);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, Messages(1000)), token)).StatusCode);
        Assert.Equal(0.05m, usage.SpentUsd);

        // 0.01 USD is left, the next call may cost 0.03: refused.
        var refused = await client.SendAsync(Post(gateway, Messages(1000)), token);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Equal(2, upstream.Requests.Count);
    }

    [Fact]
    public async Task UsdAllowance_ConcurrentCallsAreHeldAgainstTheSameRoom()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(10, 10)));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, 0.05m);
        await using var gateway = Start(upstream, usage, Priced);
        using var client = NewClient();
        var token = TestContext.Current.CancellationToken;

        var statuses = await Task.WhenAll(Enumerable.Range(0, 4).Select(async _ =>
            (await client.SendAsync(Post(gateway, Messages(1000)), token)).StatusCode));

        // Each call is bounded at about 0.0302 USD, so only one fits in 0.05 at a time; the settled cost is tiny, so later ones may follow.
        Assert.Contains(HttpStatusCode.OK, statuses);
        Assert.True(usage.SpentUsd < 0.05m);
    }

    [Fact]
    public async Task UnpricedModel_BlockPolicyRefuses()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(10, 10)));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, 5m);
        await using var gateway = Start(upstream, usage, (_, _) => ValueTask.FromResult<ModelPricing?>(null), UnpricedModelPolicy.Block);
        using var client = NewClient();

        var refused = await client.SendAsync(Post(gateway, Messages(1000)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("no price", await refused.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task UnpricedModel_WarnPolicyAdmitsAndAddsNoCost()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(10, 10)));
        var usage = new AgentExecutionUsage();
        usage.SetHeadroom(null, 5m);
        await using var gateway = Start(upstream, usage, (_, _) => ValueTask.FromResult<ModelPricing?>(null), UnpricedModelPolicy.Warn);
        using var client = NewClient();

        var response = await client.SendAsync(Post(gateway, Messages(1000)), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0m, usage.SpentUsd);
    }

    [Fact]
    public async Task WithoutAUsdAllowanceThePriceIsNeverLooked_Up()
    {
        await using var upstream = new ScriptedUpstream(_ => ScriptedUpstream.Json(200, AnthropicUsage(10, 10)));
        var lookups = 0;
        await using var gateway = Start(upstream, new AgentExecutionUsage(), (model, token) =>
        {
            Interlocked.Increment(ref lookups);
            return Priced(model, token);
        });
        using var client = NewClient();

        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(gateway, Messages(1000)), TestContext.Current.CancellationToken)).StatusCode);

        Assert.Equal(0, lookups);
    }
}
