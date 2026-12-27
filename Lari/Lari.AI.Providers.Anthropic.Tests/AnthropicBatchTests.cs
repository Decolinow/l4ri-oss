using System.Net;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Microsoft.Extensions.AI;
using Xunit;

namespace Lari.AI.Providers.Anthropic.Tests;

/// <summary>A call marked as a batch call goes through the Message Batches API and reports the batch tier.</summary>
public sealed class AnthropicBatchTests
{
    private const string Running = """{"id":"msgbatch_1","processing_status":"in_progress"}""";
    private const string Ended = """{"id":"msgbatch_1","processing_status":"ended"}""";
    private const string Succeeded = """{"custom_id":"request","result":{"type":"succeeded","message":{"id":"msg_1","model":"claude-haiku-5-5","stop_reason":"end_turn","content":[{"type":"text","text":"ok"}],"usage":{"input_tokens":7,"output_tokens":3}}}}""";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    private static ChatOptions Batch() => new()
    {
        AdditionalProperties = new AdditionalPropertiesDictionary { [PricingServiceTiers.BatchCallKey] = true }
    };

    private static (AnthropicChatClient Client, Recorder Handler, List<TimeSpan> Delays) Setup(params Func<HttpResponseMessage>[] responses)
    {
        var handler = new Recorder(responses);
        var delays = new List<TimeSpan>();
        var environment = new AnthropicRetryEnvironment(
            (delay, token) => { delays.Add(delay); token.ThrowIfCancellationRequested(); return Task.CompletedTask; }, () => 0.5);
        var options = new AnthropicOptions { ApiKey = "key", Model = "claude-haiku-5-5" };
        return (new AnthropicChatClient(options, new HttpClient(handler), ownsClient: true, catalog: null, logger: null, environment), handler, delays);
    }

    private static Func<HttpResponseMessage> Reply(string body, HttpStatusCode status = HttpStatusCode.OK)
        => () => new HttpResponseMessage(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static ChatMessage[] Hi => [new(ChatRole.User, "Hi")];

    [Fact]
    public async Task ABatchCallIsSubmittedPolledAndReadAtTheBatchTier()
    {
        var (client, handler, delays) = Setup(Reply(Running), Reply(Running), Reply(Ended), Reply(Succeeded));
        using var _ = client;

        var response = await client.GetResponseAsync(Hi, Batch(), Token);

        Assert.Equal("ok", response.Text);
        Assert.Equal(7, response.Usage!.InputTokenCount);
        Assert.Equal(PricingServiceTiers.Batch, PricingServiceTiers.Read(response.AdditionalProperties));
        Assert.Equal(
            [
                "POST /v1/messages/batches", "GET /v1/messages/batches/msgbatch_1",
                "GET /v1/messages/batches/msgbatch_1", "GET /v1/messages/batches/msgbatch_1/results"
            ],
            handler.Calls);
        Assert.Equal([TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10)], delays);
        using var body = JsonDocument.Parse(handler.Bodies[0]);
        var request = body.RootElement.GetProperty("requests")[0];
        Assert.Equal("request", request.GetProperty("custom_id").GetString());
        Assert.Equal("claude-haiku-5-5", request.GetProperty("params").GetProperty("model").GetString());
        Assert.False(request.GetProperty("params").TryGetProperty("stream", out var _));
    }

    [Fact]
    public async Task AStreamedBatchCallYieldsTheAnswerWithItsUsageAndTier()
    {
        var (client, _, _) = Setup(Reply(Ended), Reply(Succeeded));
        using var disposed = client;

        var updates = new List<ChatResponseUpdate>();
        await foreach (var update in client.GetStreamingResponseAsync(Hi, Batch(), Token))
        {
            updates.Add(update);
        }

        Assert.Equal("ok", string.Concat(updates.Select(update => update.Text)));
        Assert.Contains(updates, update => update.Contents.OfType<UsageContent>().Any(usage => usage.Details.OutputTokenCount == 3));
        Assert.Contains(updates, update => PricingServiceTiers.Read(update.AdditionalProperties) == PricingServiceTiers.Batch);
    }

    [Fact]
    public async Task AnErroredResultIsTheProvidersError()
    {
        var (client, _, _) = Setup(Reply(Ended), Reply(
            """{"custom_id":"request","result":{"type":"errored","error":{"type":"error","error":{"type":"overloaded_error","message":"busy"}}}}"""));
        using var disposed = client;

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(Hi, Batch(), Token));

        Assert.Equal(LariErrorCategory.ModelUnavailable, error.Category);
    }

    [Fact]
    public async Task AnExpiredResultFails()
    {
        var (client, _, _) = Setup(Reply(Ended), Reply("""{"custom_id":"request","result":{"type":"expired"}}"""));
        using var disposed = client;

        var error = await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(Hi, Batch(), Token));

        Assert.Equal("batch_expired", error.Data["anthropic.error_code"]);
    }

    [Fact]
    public async Task ASubmissionThatMayHaveBeenAcceptedIsNotSentTwice()
    {
        var (client, handler, _) = Setup(Reply("""{"type":"error","error":{"type":"api_error","message":"x"}}""", HttpStatusCode.InternalServerError));
        using var disposed = client;

        await Assert.ThrowsAsync<LariException>(() => client.GetResponseAsync(Hi, Batch(), Token));

        Assert.Single(handler.Calls);
    }

    [Fact]
    public async Task CancellingTheCallCancelsTheBatch()
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var (client, handler, _) = Setup(() => { cancel.Cancel(); return Reply(Running)(); }, Reply(Running));
        using var disposed = client;

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetResponseAsync(Hi, Batch(), cancel.Token));

        Assert.Equal("POST /v1/messages/batches/msgbatch_1/cancel", handler.Calls[^1]);
    }

    private sealed class Recorder(Func<HttpResponseMessage>[] responses) : HttpMessageHandler
    {
        public List<string> Calls { get; } = [];
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Bodies.Add(request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(CancellationToken.None));
            Calls.Add($"{request.Method} {request.RequestUri!.AbsolutePath}");
            return responses[Math.Min(Calls.Count - 1, responses.Length - 1)]();
        }
    }
}
