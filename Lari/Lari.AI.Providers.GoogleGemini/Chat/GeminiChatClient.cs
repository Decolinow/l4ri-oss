using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Shared.Errors;
using Lari.AI.Providers.GoogleGemini.Configuration;
using Lari.AI.Providers.GoogleGemini.Exceptions;
using Lari.AI.Providers.GoogleGemini.Http;
using Lari.AI.Providers.GoogleGemini.Media;
using Lari.AI.Providers.GoogleGemini.Wire;
using Microsoft.Extensions.AI;

namespace Lari.AI.Providers.GoogleGemini.Chat;

/// <summary>
/// Chat client for the Gemini API (<c>generativelanguage.googleapis.com</c>) authenticated by an API key. It speaks
/// <c>models/{model}:generateContent</c> and <c>:streamGenerateContent?alt=sse</c> over a plain <see cref="HttpClient"/>;
/// the key travels only as the <c>x-goog-api-key</c> header. Failures are <see cref="LariException"/>.
/// </summary>
public sealed class GeminiChatClient : IChatClient, ILariKindModelProvider
{
    private readonly GeminiOptions _options;
    private readonly GeminiRequestSender _sender;
    private readonly GeminiModelCatalog _catalog;
    private readonly HttpClient _http;
    private readonly bool _ownsClient;

    /// <summary>Creates the client over the given options. The model list is cached in <paramref name="catalogCache"/> when one is supplied.</summary>
    /// <param name="options">Resolved options; the API key and a valid chat model id are required.</param>
    /// <param name="httpClient">HTTP client to use. When <see langword="null"/> the instance creates its own client (redirects disabled, no client timeout) and disposes it in <see cref="Dispose"/>.</param>
    /// <param name="catalogCache">Optional per-credential cache shared by clients of the same host; without it every list call queries the service.</param>
    /// <exception cref="ArgumentNullException"><paramref name="options"/> is <see langword="null"/>.</exception>
    /// <exception cref="ArgumentException">The API key is empty or the chat model id contains characters other than letters, digits, dot, underscore and hyphen.</exception>
    public GeminiChatClient(GeminiOptions options, HttpClient? httpClient = null, GeminiModelCatalogCache? catalogCache = null)
        : this(options, httpClient, ownsClient: httpClient is null, catalogCache)
    {
    }

    internal GeminiChatClient(GeminiOptions options, HttpClient? httpClient, bool ownsClient, GeminiModelCatalogCache? catalogCache)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.ApiKey))
        {
            throw new ArgumentException("The Gemini API key is required.", nameof(options));
        }

        if (!GeminiRules.IsModelId(options.ChatModel))
        {
            throw new ArgumentException("The Gemini chat model must be letters, digits, dot, underscore and hyphen.", nameof(options));
        }

        _options = options;
        _ownsClient = ownsClient;
        // A redirect is never followed, so the key cannot travel to another host.
        _http = httpClient ?? new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false }) { Timeout = Timeout.InfiniteTimeSpan };
        _sender = new GeminiRequestSender(options, _http);
        _catalog = new GeminiModelCatalog(options, _sender, catalogCache);
    }

    /// <inheritdoc/>
    /// <remarks>
    /// One <c>generateContent</c> call bounded by <see cref="GeminiOptions.ChatTimeoutSeconds"/>, retries included. A 429 or 5xx answer is retried up to
    /// <see cref="GeminiOptions.MaxRetries"/> times; a timeout or a failure after the connection existed is never retried because the call may already
    /// be billed. Failures are thrown as <see cref="LariException"/> (429 rate limited, 5xx and 404 model unavailable, 401/403 unauthorized,
    /// 400/422 and safety blocks invalid request, an oversized context context-limit exceeded, anything else provider error) with the stable code in
    /// <c>Exception.Data["gemini.error_code"]</c>. The response model id is the requested model, not the service's <c>modelVersion</c>, which is
    /// reported in the <c>lari.gemini.model_version</c> additional property.
    /// </remarks>
    public async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> chatMessages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var request = GeminiChatRequestBuilder.Build(_options, chatMessages, options);
        var contents = new List<AIContent>();
        var state = new GeminiAnswerState();
        try
        {
            var response = await _sender.SendAsync(
                () => _sender.Create(HttpMethod.Post, $"/v1beta/models/{request.Model}:generateContent", request.Body),
                _options.ChatTimeoutSeconds, _options.MaxResponseBytes, cancellationToken).ConfigureAwait(false);
            using var document = GeminiJson.Parse(response.Body);
            ThrowIfError(document.RootElement);
            GeminiChatResponseReader.Read(document.RootElement, state, contents);
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }

        GeminiChatResponseReader.FoldReasoning(contents, state);
        var notes = request.Notes;
        GeminiChatResponseReader.AddNotes(state, notes);
        if (state.ModelVersion is not null)
        {
            notes["lari.gemini.model_version"] = state.ModelVersion;
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents))
        {
            ResponseId = state.ResponseId,
            // The model the caller asked for, not modelVersion ("gemini-x-001"): the price lookup is by exact id.
            ModelId = request.Model,
            FinishReason = GeminiChatResponseReader.MapFinish(state),
            Usage = state.Usage,
            AdditionalProperties = notes.Count > 0 ? notes : null
        };
    }

    /// <inheritdoc/>
    /// <remarks>
    /// Streams <c>streamGenerateContent?alt=sse</c>. A retry happens only before the response body opens. The whole stream is bounded by
    /// <see cref="GeminiOptions.ChatTimeoutSeconds"/> and abandoned after <see cref="GeminiOptions.StreamIdleTimeoutSeconds"/> without a line. Content updates come first,
    /// then one update with the finish reason, signatures and notes (<c>lari.gemini.stream_truncated</c> when the stream ended without a finish reason),
    /// then one update carrying the usage.
    /// </remarks>
    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> chatMessages,
        ChatOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var request = GeminiChatRequestBuilder.Build(_options, chatMessages, options);
        GeminiStream stream;
        try
        {
            // A retry happens only here, before the first byte of the body: a stream cut half way may already be billed.
            stream = await _sender.OpenStreamAsync(
                () => _sender.Create(HttpMethod.Post, $"/v1beta/models/{request.Model}:streamGenerateContent?alt=sse", request.Body),
                _options.ChatTimeoutSeconds, cancellationToken).ConfigureAwait(false);
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }

        using (stream)
        {
            using var reader = new StreamReader(stream.Body, Encoding.UTF8);
            using var idle = CancellationTokenSource.CreateLinkedTokenSource(stream.Token);
            var state = new GeminiAnswerState();
            var sawChunk = false;
            ExceptionDispatchInfo? interrupted = null;
            while (true)
            {
                string? payload;
                try
                {
                    payload = await NextEventAsync(reader, idle, cancellationToken, stream.Token).ConfigureAwait(false);
                }
                catch (Exception error)
                {
                    interrupted = ExceptionDispatchInfo.Capture(
                        error is GeminiException gemini ? GeminiChatErrors.ToLari(gemini) : error);
                    break;
                }

                if (payload is null)
                {
                    break;
                }

                var contents = new List<AIContent>();
                try
                {
                    using var document = ParseChunk(payload);
                    if (document is null)
                    {
                        continue;
                    }

                    sawChunk = true;

                    ThrowIfError(document.RootElement);
                    GeminiChatResponseReader.Read(document.RootElement, state, contents);
                }
                catch (GeminiException error)
                {
                    interrupted = ExceptionDispatchInfo.Capture(GeminiChatErrors.ToLari(error));
                    break;
                }

                if (contents.Count > 0)
                {
                    yield return new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        ResponseId = state.ResponseId,
                        ModelId = request.Model,
                        Contents = contents
                    };
                }
            }

            if (interrupted is not null)
            {
                // What the stream reported before it stopped (a cancellation or a failure) is still billed by the provider.
                if (state.Usage is { } partial)
                {
                    var partialUpdate = new ChatResponseUpdate
                    {
                        Role = ChatRole.Assistant,
                        ResponseId = state.ResponseId,
                        ModelId = request.Model,
                        AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.usage.partial"] = true }
                    };
                    partialUpdate.Contents.Add(new UsageContent(partial)
                    {
                        AdditionalProperties = new AdditionalPropertiesDictionary { ["lari.usage.partial"] = true }
                    });
                    yield return partialUpdate;
                }

                interrupted.Throw();
            }

            var notes = request.Notes;
            GeminiChatResponseReader.AddNotes(state, notes);
            if (state.ModelVersion is not null)
            {
                notes["lari.gemini.model_version"] = state.ModelVersion;
            }

            if (state.FinishReasonRaw is null && !state.Blocked && sawChunk)
            {
                // The stream ended without a finish reason: cut short, or an unusual answer. The text is kept.
                notes["lari.gemini.stream_truncated"] = true;
            }

            var final = new ChatResponseUpdate
            {
                Role = ChatRole.Assistant,
                ResponseId = state.ResponseId,
                ModelId = request.Model,
                FinishReason = GeminiChatResponseReader.MapFinish(state),
                AdditionalProperties = notes.Count > 0 ? notes : null
            };
            if (GeminiChatResponseReader.SignatureContent(state) is { } signatures)
            {
                final.Contents.Add(signatures);
            }

            if (final.FinishReason is not null || final.Contents.Count > 0 || notes.Count > 0)
            {
                yield return final;
            }

            if (state.Usage is { } usage)
            {
                var usageUpdate = new ChatResponseUpdate { Role = ChatRole.Assistant, ResponseId = state.ResponseId, ModelId = request.Model };
                usageUpdate.Contents.Add(new UsageContent(usage));
                yield return usageUpdate;
            }
        }
    }

    /// <summary>Lists the chat models of the Gemini API (models that support <c>generateContent</c>, minus known non-chat ids), cached per credential for <see cref="GeminiOptions.ModelCatalogCacheMinutes"/>; a static fallback list is returned when the service list cannot be read.</summary>
    public Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(CancellationToken cancellationToken = default)
        => ListModelsCoreAsync(cancellationToken);

    /// <summary>Lists the models of one kind the Gemini API offers: <c>chat</c>, <c>embedding</c>, <c>image</c>, <c>video</c>, <c>speech</c> or <c>music</c>.</summary>
    public async Task<IReadOnlyList<LariModelInfo>> ListModelsAsync(string kind, CancellationToken cancellationToken = default)
    {
        try
        {
            return await _catalog.ListByKindAsync(kind, cancellationToken).ConfigureAwait(false);
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }
    }

    private async Task<IReadOnlyList<LariModelInfo>> ListModelsCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _catalog.ListChatModelsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (GeminiException error)
        {
            throw GeminiChatErrors.ToLari(error);
        }
    }

    /// <inheritdoc/>
    /// <remarks>Returns <see cref="ChatClientMetadata"/> (provider <c>google-gemini</c>, base URL, chat model) and, when no service key is given, this instance for a type it is assignable to.</remarks>
    public object? GetService(Type serviceType, object? serviceKey = null)
        => serviceType == typeof(ChatClientMetadata)
            ? new ChatClientMetadata(GeminiOptions.ChatModuleName, new Uri(_options.BaseUrl), _options.ChatModel)
            : serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    /// <summary>Disposes the HTTP client only when this instance created it; clients obtained from a factory belong to the factory.</summary>
    public void Dispose()
    {
        if (_ownsClient)
        {
            _http.Dispose();
        }
    }

    /// <summary>
    /// Reads the next server-sent event: the joined <c>data:</c> lines up to a blank line. Returns null at the end of the
    /// stream. A stream with no line for <see cref="GeminiOptions.StreamIdleTimeoutSeconds"/> is abandoned.
    /// </summary>
    private async Task<string?> NextEventAsync(
        StreamReader reader, CancellationTokenSource idle, CancellationToken caller, CancellationToken deadline)
    {
        var data = new StringBuilder();
        while (true)
        {
            string? line;
            try
            {
                if (_options.StreamIdleTimeoutSeconds > 0)
                {
                    idle.CancelAfter(TimeSpan.FromSeconds(_options.StreamIdleTimeoutSeconds));
                }

                line = await reader.ReadLineAsync(idle.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException exception) when (!caller.IsCancellationRequested)
            {
                throw new GeminiException(
                    GeminiErrorCategory.OutcomeUnknown,
                    deadline.IsCancellationRequested
                        ? "The Gemini stream did not finish within the call deadline."
                        : "The Gemini stream was idle for too long and was abandoned.",
                    isOutcomeUnknown: true,
                    innerException: exception);
            }
            catch (IOException exception)
            {
                throw new GeminiException(
                    GeminiErrorCategory.OutcomeUnknown, "The Gemini stream broke before it ended.", isOutcomeUnknown: true, innerException: exception);
            }

            if (line is null)
            {
                return data.Length > 0 ? data.ToString() : null;
            }

            if (line.Length == 0)
            {
                if (data.Length > 0)
                {
                    return data.ToString();
                }

                continue;
            }

            if (line.StartsWith("data:", StringComparison.Ordinal))
            {
                if (data.Length > 0)
                {
                    data.Append('\n');
                }

                data.Append(line.AsSpan(5).TrimStart());
            }

            // Comments (":") and other fields (event:, id:, retry:) carry nothing the chat needs.
        }
    }

    private static JsonDocument? ParseChunk(string payload)
    {
        if (payload.Length == 0 || payload == "[DONE]")
        {
            return null;
        }

        return GeminiJson.Parse(Encoding.UTF8.GetBytes(payload));
    }

    /// <summary>An <c>error</c> object in the body (an error event inside a stream, or a 200 that carries one) becomes the matching failure.</summary>
    private void ThrowIfError(JsonElement root)
    {
        if (GeminiJson.Prop(root, "error") is not { ValueKind: JsonValueKind.Object } error)
        {
            return;
        }

        var code = GeminiJson.Long(error, "code") is { } number ? (System.Net.HttpStatusCode)(int)number : System.Net.HttpStatusCode.InternalServerError;
        var status = GeminiJson.Str(error, "status");
        var message = GeminiJson.Str(error, "message");
        var category = GeminiErrorMapper.Categorize(code, status, message);
        var text = GeminiErrorMapper.Redact(
            $"Gemini reported an error ({(int)code} {status}){(string.IsNullOrWhiteSpace(message) ? "." : ": " + GeminiErrorMapper.Bounded(message))}",
            _options.ApiKey);
        throw new GeminiException(category, text, code);
    }
}
