using Lari.AI.Core.Shared.Errors;
using Xunit;

namespace Lari.AI.Core.Tests.Shared.Errors;

public sealed class ContextOverflowMessageTests
{
    [Theory]
    // OpenAI Chat Completions, Responses and the SDK's rendering of the code.
    [InlineData("This model's maximum context length is 8192 tokens. However, your messages resulted in 9001 tokens. Please reduce the length of the messages.")]
    [InlineData("Your input exceeds the context window of this model. Please adjust your input and try again.")]
    [InlineData("HTTP 400 (invalid_request_error: context_length_exceeded)")]
    // Anthropic.
    [InlineData("prompt is too long: 1081476 tokens > 1000000 maximum")]
    [InlineData("input length and `max_tokens` exceed context limit: 188240 + 21333 > 204798, decrease input length or `max_tokens` and try again")]
    // Gemini and Vertex AI.
    [InlineData("The input token count (1200000) exceeds the maximum number of tokens allowed (1048575).")]
    [InlineData("Unable to submit request because the input token count is 40000 but model only supports up to 32768. Reduce the input token count and try again.")]
    [InlineData("Your input context is too long.")]
    // Amazon Bedrock model families.
    [InlineData("Input is too long for requested model.")]
    [InlineData("Input Tokens Exceeded: Number of input tokens exceeds maximum length. Please update the input to try again.")]
    [InlineData("400 Bad Request: Too many input tokens. Max input tokens: 8192, request input token count: 9875")]
    [InlineData("The model returned the following errors: This model's maximum context length is 131072 tokens.")]
    // Z.ai.
    [InlineData("Prompt too long")]
    [InlineData("tokens in request more than max tokens allowed")]
    // Pollinations writes a typographic apostrophe.
    [InlineData("The input exceeds the model\u2019s context window. Shorten it before retrying.")]
    // llama.cpp, vLLM, Ollama and LM Studio.
    [InlineData("request (13000 tokens) exceeds the available context size (8192 tokens), try increasing it")]
    [InlineData("input (600 tokens) is larger than the max context size (512 tokens). skipping")]
    [InlineData("Context size has been exceeded.")]
    [InlineData("This model's maximum context length is 32768 tokens. However, your prompt contains at least 32769 input tokens, which exceeds this limit even without any output tokens. Please reduce the length of the input prompt.")]
    [InlineData("the input length exceeds the context length")]
    [InlineData("the prompt is longer than the context length currently available to the model; shorten the prompt, adjust the context length in settings, or use a model with a longer context length")]
    [InlineData("Trying to keep the first 15857 tokens when context the overflows. However, the model is loaded with context length of only 4096 tokens, which is not enough.")]
    public void Matches_ContextOverflowAnswers(string message)
        => Assert.True(ContextOverflowMessage.Matches(message));

    [Theory]
    // OpenAI: one request over the tokens-per-minute limit (429).
    [InlineData("Request too large for gpt-4o on tokens per min (TPM): Limit 30000, Requested 49634. The input or output tokens must be reduced in order to run successfully.")]
    [InlineData("Rate limit reached for gpt-4o on tokens per min (TPM): token limit 30000.")]
    // Azure OpenAI (429).
    [InlineData("Requests to the ChatCompletions_Create Operation have exceeded token rate limit of your current OpenAI S0 pricing tier.")]
    // Amazon Bedrock throttling.
    [InlineData("Too many tokens, please wait before trying again.")]
    [InlineData("Too many tokens per day, please wait before trying again.")]
    // Output limits, which a shorter prompt does not solve.
    [InlineData("The maximum tokens you requested exceeds the model limit of 4096.")]
    [InlineData("max_tokens is too large: 100000. This model supports at most 16384 completion tokens.")]
    [InlineData("max_tokens: 100000 > 64000, which is the maximum allowed number of output tokens for this model")]
    // Other failures that mention a context or tokens.
    [InlineData("Invalid value for context_length.")]
    [InlineData("The token limit of this API key was reached.")]
    [InlineData("Unauthorized: invalid API key")]
    [InlineData("")]
    [InlineData(null)]
    public void DoesNotMatch_RateQuotaOutputAndUnrelatedFailures(string? message)
        => Assert.False(ContextOverflowMessage.Matches(message));
}
