using System.Text;
using System.Text.Json;
using Lari.AI.Core.Billing.Domain;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Shared.Http;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Providers.Anthropic.Chat;

// The Message Batches side of the client: https://platform.claude.com/docs/en/build-with-claude/batch-processing.
public sealed partial class AnthropicChatClient
{
    private const string BatchPath = "v1/messages/batches";
    private const long MaxBatchAnswerBytes = 32_000_000;
    private static readonly TimeSpan FirstBatchPoll = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan LongestBatchPoll = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan BatchSubmitTimeout = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan BatchCancelTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Sends the request as a batch of one and waits for it to end.</summary>
    private async Task<ChatResponse> GetBatchResponseAsync(BuiltRequest request, CancellationToken cancellationToken)
    {
        for (var thinkingDropped = false; ;)
        {
            var result = await RunBatchAsync(request, cancellationToken);
            var type = result.GetProperty("type").GetString();
            if (type == "succeeded")
            {
                var response = ReadMessage(result.GetProperty("message"), request);
                (response.AdditionalProperties ??= [])[PricingServiceTiers.NoteKey] = PricingServiceTiers.Batch;
                return response;
            }

            if (type != "errored")
                throw LocalError(LariErrorCategory.ProviderError, type == "expired" ? "batch_expired" : "batch_canceled",
                    $"The Anthropic batch request ended without an answer ({(type == "expired" ? "expired" : "canceled")}).");

            var info = AnthropicErrorInfo.FromStreamEvent(result.GetProperty("error"));
            if (info.Type == "invalid_request_error")
                info = info with { HttpStatus = 400 };
            // The same recovery as for a direct call: replayed thinking blocks of another conversation are left out, once.
            if (!thinkingDropped && IsThinkingBindingMismatch(info) && TryDropThinkingBlocks(request.Body, CanDisableThinking(request.Body)))
            {
                thinkingDropped = true;
                request.Notes["lari.anthropic.thinking_blocks_dropped"] = true;
                AnthropicDiagnostics.RecordThinkingBlocksDropped(AnthropicDiagnostics.ReasonBindingMismatch);
                continue;
            }

            throw info.ToException(request.Body["model"] as string);
        }
    }

    /// <summary>The <c>result</c> object of the one request of a new batch.</summary>
    private async Task<JsonElement> RunBatchAsync(BuiltRequest request, CancellationToken cancellationToken)
    {
        var submission = new Dictionary<string, object?>
        {
            ["requests"] = new[] { new Dictionary<string, object?> { ["custom_id"] = "request", ["params"] = request.Body } }
        };
        cancellationToken.ThrowIfCancellationRequested();
        // Not cancellable by the caller: a submission abandoned halfway can still be accepted, and then nobody knows its id.
        using var submitting = new CancellationTokenSource(BatchSubmitTimeout);
        var batch = await SendForJsonAsync(
            HttpMethod.Post, BatchPath, submission, new RetryState(request.Notes) { RejectedOnly = true }, submitting.Token);
        var id = batch.GetProperty("id").GetString()
            ?? throw LocalError(LariErrorCategory.ProviderError, "invalid_batch", "Anthropic returned a batch without an id.");
        var path = $"{BatchPath}/{Uri.EscapeDataString(id)}";

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var wait = FirstBatchPoll; batch.GetProperty("processing_status").GetString() != "ended";)
            {
                await _retryEnvironment.Delay(wait, cancellationToken);
                wait = wait * 2 < LongestBatchPoll ? wait * 2 : LongestBatchPoll;
                batch = await SendForJsonAsync(HttpMethod.Get, path, null, new RetryState(request.Notes), cancellationToken);
            }
        }
        catch
        {
            // Nobody will read the answer of a batch that is left running, and it would still be billed.
            await CancelBatchAsync(id, path);
            throw;
        }

        using var response = await SendAsync(HttpMethod.Get, path + "/results", null, new RetryState(request.Notes), cancellationToken);
        var lines = await BoundedBodyReader.TryReadAsync(response.Content, MaxBatchAnswerBytes, cancellationToken)
            ?? throw LocalError(LariErrorCategory.ProviderError, "invalid_batch", "Anthropic returned a batch result that is too large.");
        var line = Encoding.UTF8.GetString(lines).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .FirstOrDefault()
            ?? throw LocalError(LariErrorCategory.ProviderError, "invalid_batch", "Anthropic returned an empty batch result.");
        using var json = JsonDocument.Parse(line);
        return json.RootElement.GetProperty("result").Clone();
    }

    private async Task<JsonElement> SendForJsonAsync(
        HttpMethod method, string path, Dictionary<string, object?>? body, RetryState retry, CancellationToken cancellationToken)
    {
        using var response = await SendAsync(method, path, body, retry, cancellationToken);
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken);
        return json.RootElement.Clone();
    }

    private async Task CancelBatchAsync(string id, string path)
    {
        using var timeout = new CancellationTokenSource(BatchCancelTimeout);
        try
        {
            using var response = await SendAsync(
                HttpMethod.Post, path + "/cancel", null, new RetryState(new AdditionalPropertiesDictionary()), timeout.Token);
        }
        catch (Exception exception)
        {
            _logger.LogWarning("Anthropic batch {BatchId} could not be canceled ({Error}); it may still be processed and billed.",
                id, exception.GetType().Name);
        }
    }
}
