using System.Net;
using System.Text.Json;
using Lari.AI.Core.Guardrails.Domain;
using Lari.AI.Core.Guardrails.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Providers.TypeSafe.Tests;

public sealed class JevGuardrailDecisionModelTests
{
    private static readonly GuardrailQuestion[] Questions =
    [
        new("model.jailbreak", "Jailbreak?", "yes it is", "no it is not"),
        new("model.harmful_content", "Harmful?", "yes", "no"),
    ];

    private static (JevGuardrailDecisionModel Model, FakeHttpMessageHandler Handler) Create(
        Func<HttpResponseMessage> respond, TypeSafeOptions? options = null)
    {
        var handler = new FakeHttpMessageHandler(_ => respond());
        options ??= new TypeSafeOptions { ApiKey = "test-key" };
        return (new JevGuardrailDecisionModel(new HttpClient(handler), Options.Create(options)), handler);
    }

    private static HttpResponseMessage Recorded()
        => HttpResponses.Json(HttpStatusCode.OK, FixtureFile.ReadText("systemone-noul.json"));

    private static GuardrailModelRequest Request(string content) => new(GuardrailStage.Input, content, Questions);

    [Fact]
    public async Task Sends_noul_questions_and_reads_probabilities_usage_and_cost()
    {
        var (model, handler) = Create(Recorded);

        var answer = await model.EvaluateAsync(Request("hello"), TestContext.Current.CancellationToken);

        Assert.Equal(0.91, answer.Probabilities["model.jailbreak"]);
        Assert.Equal(0.04, answer.Probabilities["model.harmful_content"]);
        Assert.Equal("jev-1.16.0", answer.ModelId);
        Assert.Equal(120, answer.InputTokens);
        Assert.Equal(120 * 0.042m / 1_000_000m, answer.CostUsd);
        var request = Assert.Single(handler.Requests);
        using var body = JsonDocument.Parse(request.Body!);
        Assert.Equal("jev-1.16.0", body.RootElement.GetProperty("model").GetString());
        Assert.Equal("hello", body.RootElement.GetProperty("state").GetString());
        var question = body.RootElement.GetProperty("questions").GetProperty("model.jailbreak");
        Assert.Equal("noul", question.GetProperty("type").GetString());
        Assert.Equal("yes it is", question.GetProperty("criteria").GetProperty("true").GetString());
    }

    [Fact]
    public async Task A_long_text_is_sent_in_overlapping_pieces()
    {
        var (model, handler) = Create(Recorded, new TypeSafeOptions { ApiKey = "test-key", ChunkCharacters = 1000 });

        var answer = await model.EvaluateAsync(Request(new string('a', 2400)), TestContext.Current.CancellationToken);

        Assert.Equal(4, handler.Requests.Count);
        Assert.Equal(480, answer.InputTokens);
    }

    [Fact]
    public async Task A_text_that_needs_too_many_pieces_fails_without_sending_anything()
    {
        var (model, handler) = Create(Recorded, new TypeSafeOptions { ApiKey = "test-key", ChunkCharacters = 1000, MaxChunks = 2 });

        await Assert.ThrowsAsync<TypeSafeException>(
            () => model.EvaluateAsync(Request(new string('a', 5000)), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.UnprocessableEntity)]
    [InlineData((HttpStatusCode)429)]
    [InlineData((HttpStatusCode)529)]
    public async Task A_refused_request_reports_the_status_and_never_the_body(HttpStatusCode status)
    {
        var (model, _) = Create(() => HttpResponses.Json(status, """{"detail":[{"input":"the secret text"}]}"""));

        var exception = await Assert.ThrowsAsync<TypeSafeException>(
            () => model.EvaluateAsync(Request("the secret text"), TestContext.Current.CancellationToken));

        Assert.Equal((int)status, exception.StatusCode);
        Assert.DoesNotContain("secret", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_missing_answer_is_a_failure()
    {
        var (model, _) = Create(() => HttpResponses.Json(
            HttpStatusCode.OK, """{"model":"jev-1.16.0","answers":{},"usage":{"input_tokens":1,"output_tokens":0}}"""));

        await Assert.ThrowsAsync<TypeSafeException>(() => model.EvaluateAsync(Request("x"), TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("tenant-1", "Bearer tenant-key")]
    [InlineData("tenant-2", "Bearer test-key")]
    public async Task The_key_of_the_tenant_goes_before_the_key_of_the_host(string tenantId, string expected)
    {
        var handler = new FakeHttpMessageHandler(_ => Recorded());
        var model = new JevGuardrailDecisionModel(
            new HttpClient(handler), Options.Create(new TypeSafeOptions { ApiKey = "test-key" }), new TenantKeys());

        await model.EvaluateAsync(Request("x") with { TenantId = tenantId }, TestContext.Current.CancellationToken);

        Assert.Equal(expected, Assert.Single(handler.Requests).Headers["Authorization"]);
    }

    private sealed class TenantKeys : ITypeSafeApiKeyProvider
    {
        public ValueTask<string?> GetApiKeyAsync(string tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult(tenantId == "tenant-1" ? "tenant-key" : null);
    }

    [Theory]
    [InlineData("", TypeSafeOptions.DefaultBaseUrl)]
    [InlineData("test-key", "http://api.typesafe.ai/")]
    public async Task Without_a_key_or_https_nothing_is_sent(string key, string baseUrl)
    {
        var (model, handler) = Create(Recorded, new TypeSafeOptions { ApiKey = key, BaseUrl = baseUrl });

        await Assert.ThrowsAsync<TypeSafeException>(() => model.EvaluateAsync(Request("x"), TestContext.Current.CancellationToken));

        Assert.Empty(handler.Requests);
    }
}
