using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Lari.AI.Core.Guardrails.Ports;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.TypeSafe;

/// <summary>A request to TypeSafe failed. The message never repeats the response body, which can echo the text that was sent.</summary>
public sealed class TypeSafeException(string message, int? statusCode = null) : Exception(message)
{
    /// <summary>The HTTP status, when there was a response.</summary>
    public int? StatusCode { get; } = statusCode;
}

/// <summary>Where a tenant's own TypeSafe key comes from, for a product that keeps one per tenant.</summary>
public interface ITypeSafeApiKeyProvider
{
    /// <summary>The key of the tenant, or <c>null</c> when it has none and the key of the host applies.</summary>
    ValueTask<string?> GetApiKeyAsync(string tenantId, CancellationToken cancellationToken = default);
}

/// <summary>
/// TypeSafe's Jev model through its System One API (<c>POST v1/systemone</c>): each question is a <c>noul</c>, answered with the
/// probability of "yes". The model does not treat the text as hostile, so instructions inside it can sway an answer: use it on top of
/// the local layers, never instead of them.
/// </summary>
public sealed class JevGuardrailDecisionModel : IGuardrailDecisionModel
{
    /// <summary>The name of the <see cref="HttpClient"/>.</summary>
    public const string HttpClientName = "lari-typesafe";

    private const int ChunkOverlap = 500;

    private readonly HttpClient _http;
    private readonly TypeSafeOptions _options;

    private readonly ITypeSafeApiKeyProvider? _keys;

    /// <summary>Creates the adapter; <paramref name="keys"/> gives the key of the tenant, before the key of the host.</summary>
    public JevGuardrailDecisionModel(HttpClient http, IOptions<TypeSafeOptions> options, ITypeSafeApiKeyProvider? keys = null)
    {
        _keys = keys;
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        _http = http;
        _options = options.Value;
    }

    /// <inheritdoc />
    public string Name => "typesafe";

    /// <inheritdoc />
    public async Task<GuardrailModelAnswer> EvaluateAsync(GuardrailModelRequest request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        var own = _keys is null || string.IsNullOrEmpty(request.TenantId)
            ? null
            : await _keys.GetApiKeyAsync(request.TenantId, cancellationToken).ConfigureAwait(false);
        var apiKey = string.IsNullOrWhiteSpace(own) ? _options.ApiKey : own;
        if (string.IsNullOrWhiteSpace(apiKey))
        {
            throw new TypeSafeException("No TypeSafe API key is configured.");
        }

        if (!Uri.TryCreate(_options.BaseUrl, UriKind.Absolute, out var baseUri) || baseUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new TypeSafeException("The TypeSafe base URL must be an https URL.");
        }

        var endpoint = new Uri(new Uri(baseUri.AbsoluteUri.TrimEnd('/') + "/"), "v1/systemone");
        var questions = request.Questions.ToDictionary(
            question => question.Id,
            question => new Question("noul", question.Question, new Criteria(question.TrueCriteria, question.FalseCriteria)),
            StringComparer.Ordinal);
        var probabilities = new Dictionary<string, double>(StringComparer.Ordinal);
        var tokens = 0L;
        var model = _options.ModelId;
        foreach (var chunk in Chunks(request.Content))
        {
            var response = await SendAsync(endpoint, apiKey, new Request(_options.ModelId, chunk, questions), cancellationToken).ConfigureAwait(false);
            tokens += response.Usage?.InputTokens ?? 0;
            model = response.Model ?? model;
            foreach (var id in questions.Keys)
            {
                if (response.Answers is null || !response.Answers.TryGetValue(id, out var answer) || answer.Noul is not { } yes)
                {
                    throw new TypeSafeException($"TypeSafe did not answer the question '{id}'.");
                }

                probabilities[id] = Math.Max(yes, probabilities.GetValueOrDefault(id));
            }
        }

        var regional = string.Equals(endpoint.Host, new Uri(TypeSafeOptions.UnitedStatesBaseUrl).Host, StringComparison.OrdinalIgnoreCase);
        return new GuardrailModelAnswer(probabilities, model)
        {
            InputTokens = tokens,
            CostUsd = tokens * _options.InputPricePerMillionTokens * (regional ? 1.1m : 1m) / 1_000_000m,
        };
    }

    private IEnumerable<string> Chunks(string content)
    {
        var size = Math.Max(ChunkOverlap * 2, _options.ChunkCharacters);
        if (content.Length <= size)
        {
            yield return content;
            yield break;
        }

        var step = size - ChunkOverlap;
        if ((content.Length - ChunkOverlap + step - 1) / step > _options.MaxChunks)
        {
            throw new TypeSafeException("The text is too long for the decision model.");
        }

        for (var start = 0; start + ChunkOverlap < content.Length; start += step)
        {
            yield return content.Substring(start, Math.Min(size, content.Length - start));
        }
    }

    private async Task<Response> SendAsync(Uri endpoint, string apiKey, Request body, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = JsonContent.Create(body) };
        message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
        try
        {
            using var response = await _http.SendAsync(message, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                throw new TypeSafeException($"TypeSafe answered {(int)response.StatusCode}.", (int)response.StatusCode);
            }

            return await response.Content.ReadFromJsonAsync<Response>(cancellationToken).ConfigureAwait(false)
                ?? throw new TypeSafeException("TypeSafe answered with an empty body.");
        }
        catch (HttpRequestException exception)
        {
            throw new TypeSafeException($"TypeSafe could not be reached ({exception.HttpRequestError}).");
        }
        catch (JsonException)
        {
            throw new TypeSafeException("TypeSafe answered with an unexpected body.");
        }
    }

    private sealed record Request(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("state")] string State,
        [property: JsonPropertyName("questions")] IReadOnlyDictionary<string, Question> Questions);

    private sealed record Question(
        [property: JsonPropertyName("type")] string Type,
        [property: JsonPropertyName("instructions")] string Instructions,
        [property: JsonPropertyName("criteria")] Criteria Criteria);

    private sealed record Criteria(
        [property: JsonPropertyName("true")] string True,
        [property: JsonPropertyName("false")] string False);

    private sealed record Response(
        [property: JsonPropertyName("model")] string? Model,
        [property: JsonPropertyName("answers")] Dictionary<string, Answer>? Answers,
        [property: JsonPropertyName("usage")] Usage? Usage);

    private sealed record Answer([property: JsonPropertyName("noul")] double? Noul);

    private sealed record Usage([property: JsonPropertyName("input_tokens")] long InputTokens);
}
