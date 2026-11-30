using Lari.AI.Runtime.Billing.Application;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Lari.AI.Core.Agents.Domain;
using Lari.AI.Core.Billing.Domain;
using Microsoft.Extensions.Logging;

namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>The wire family of a provider, which decides the paths the gateway forwards and where usage is reported.</summary>
public enum CliGatewayFamily
{
    /// <summary>Anthropic Messages.</summary>
    Anthropic = 0,

    /// <summary>OpenAI Responses and chat completions (also Azure OpenAI, OpenRouter, OpenCode Zen and generic compatible endpoints).</summary>
    OpenAi = 1
}

/// <summary>Which providers the metering gateway supports and where each one's upstream lives by default.</summary>
public static class CliGatewayRouting
{
    /// <summary>Whether the metering gateway supports the provider.</summary>
    public static bool IsSupported(string provider) => provider is "anthropic" or "openai" or "azure-openai" or "openai-compatible" or "openrouter" or "opencode";

    /// <summary>
    /// The request family of the provider: Anthropic for <c>anthropic</c>, OpenAI for all others.
    /// </summary>
    public static CliGatewayFamily FamilyOf(string provider) => provider == "anthropic" ? CliGatewayFamily.Anthropic : CliGatewayFamily.OpenAi;

    /// <summary>
    /// The upstream a CLI talks to when the connection sets no <c>BaseUrl</c>. OpenCode's Anthropic provider (an AI SDK package) includes
    /// <c>/v1</c> in its base URL, Claude Code adds it itself.
    /// </summary>
    public static string? DefaultBaseUrl(string executionKind, string provider) => provider switch
    {
        "anthropic" => executionKind == AgentExecutionKinds.OpenCode ? "https://api.anthropic.com/v1" : "https://api.anthropic.com",
        "openai" => "https://api.openai.com/v1",
        "openrouter" => "https://openrouter.ai/api/v1",
        "opencode" => "https://opencode.ai/zen/v1",
        _ => null
    };

    /// <summary>The credential header the upstream expects.</summary>
    public static (string Name, string Prefix) CredentialHeader(string provider) => provider switch
    {
        "anthropic" => ("x-api-key", string.Empty),
        "azure-openai" => ("api-key", string.Empty),
        _ => ("Authorization", "Bearer ")
    };
}

/// <summary>Where one attempt's gateway forwards to, and the credential it injects there. Neither ever reaches the CLI.</summary>
public sealed record CliGatewayUpstream(string Provider, Uri BaseUri, string ApiKey)
{
    /// <summary>The request family of the connection's provider.</summary>
    public CliGatewayFamily Family => CliGatewayRouting.FamilyOf(Provider);
}

/// <summary>
/// A per-attempt metering proxy on the loopback interface. The CLI is given its address and a random token in place of the provider
/// credential; the gateway forwards the allowed model endpoints to the real upstream with the real credential, streams the response
/// back unchanged, and adds the usage each response reports to the attempt as the calls happen. Before forwarding a call it refuses
/// the call when a conservative bound for it would not fit in what is left of the attempt's allowance, so the overshoot is at most
/// the calls already in flight.
/// </summary>
public sealed class CliMeteringGateway : IAsyncDisposable
{
    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxConnections = 32;
    /// <summary>The output allowance assumed for a call that does not declare one (the provider then decides the limit).</summary>
    public const int UndeclaredOutputTokens = 4096;

    private static readonly TimeSpan RequestReadTimeout = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(5);

    /// <summary>The system proxy for everything except loopback: an upstream on this host (a local gateway) is never sent through a proxy.</summary>
    private sealed class LoopbackBypassProxy : IWebProxy
    {
        public ICredentials? Credentials { get; set; }

        public Uri? GetProxy(Uri destination) => destination.IsLoopback ? null : HttpClient.DefaultProxy.GetProxy(destination);

        public bool IsBypassed(Uri host) => host.IsLoopback || HttpClient.DefaultProxy.IsBypassed(host);
    }

    private static readonly HttpClient SharedClient = new(new SocketsHttpHandler
    {
        Proxy = new LoopbackBypassProxy(),
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(15)
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
    {
        "host", "content-length", "transfer-encoding", "connection", "keep-alive", "upgrade", "te", "trailer", "expect",
        "proxy-authorization", "proxy-connection", "accept-encoding", "authorization", "x-api-key", "api-key"
    };

    private static readonly HashSet<string> NotReturned = new(StringComparer.OrdinalIgnoreCase)
    {
        "transfer-encoding", "content-length", "connection", "keep-alive", "upgrade", "trailer", "proxy-connection", "content-encoding"
    };

    private readonly CliGatewayUpstream _upstream;
    private readonly AgentExecutionUsage _usage;
    private readonly CliGatewayOptions _options;
    private readonly string _kind;
    private readonly ILogger? _logger;
    private readonly HttpClient _client;
    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _lifetime;
    private readonly byte[] _token;
    private readonly string _basePath;
    private readonly SemaphoreSlim _concurrency;
    private readonly SemaphoreSlim _connections = new(MaxConnections);
    private readonly Task _accept;
    private readonly ConcurrentDictionary<Task, byte> _handlers = new();
    private readonly object _gate = new();
    private long _reserved;
    private decimal _reservedUsd;
    private readonly Func<string, CancellationToken, ValueTask<ModelPricing?>>? _price;
    private readonly UnpricedModelPolicy _unpricedPolicy;
    private readonly DefaultCostCalculator _costs = new();
    private int _warnedUnpriced;

    private CliMeteringGateway(string kind, CliGatewayUpstream upstream, AgentExecutionUsage usage, CliGatewayOptions options,
        TimeSpan lifetime, ILogger? logger, HttpClient? client,
        Func<string, CancellationToken, ValueTask<ModelPricing?>>? price, UnpricedModelPolicy unpricedPolicy)
    {
        _price = price;
        _unpricedPolicy = unpricedPolicy;
        _kind = kind;
        _upstream = upstream;
        _usage = usage;
        _options = options;
        _logger = logger;
        _client = client ?? SharedClient;
        _concurrency = new SemaphoreSlim(Math.Max(1, options.MaxConcurrentUpstream));
        _token = RandomNumberGenerator.GetBytes(32);
        Token = Convert.ToHexString(_token);
        _basePath = upstream.BaseUri.AbsolutePath.TrimEnd('/');
        _listener = new TcpListener(IPAddress.Loopback, 0);
        _listener.Start();
        BaseUrl = $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}{_basePath}";
        _lifetime = new CancellationTokenSource(lifetime);
        _accept = Task.Run(AcceptLoopAsync);
    }

    /// <summary>The address to give the CLI in place of the connection's <c>BaseUrl</c>; it keeps the upstream's path so the CLI builds the same URLs.</summary>
    public string BaseUrl { get; }

    /// <summary>The credential to give the CLI in place of the provider key. It exists only for this attempt.</summary>
    public string Token { get; }

    /// <summary>Starts the gateway for one attempt; it also marks the attempt as metered by the gateway, so the CLI's own usage reports are not added again.</summary>
    public static CliMeteringGateway Start(string executionKind, CliGatewayUpstream upstream, AgentExecutionUsage usage,
        CliGatewayOptions options, TimeSpan lifetime, ILogger? logger = null, HttpClient? client = null,
        Func<string, CancellationToken, ValueTask<ModelPricing?>>? price = null, UnpricedModelPolicy unpricedPolicy = UnpricedModelPolicy.Warn)
    {
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(usage);
        ArgumentNullException.ThrowIfNull(options);
        var gateway = new CliMeteringGateway(executionKind, upstream, usage, options, lifetime, logger, client, price, unpricedPolicy);
        usage.SetGatewayMetered();
        return gateway;
    }

    private async Task AcceptLoopAsync()
    {
        try
        {
            while (!_lifetime.IsCancellationRequested)
            {
                var client = await _listener.AcceptTcpClientAsync(_lifetime.Token);
                if (!_connections.Wait(0))
                {
                    client.Dispose();
                    continue;
                }
                var handler = Task.Run(() => HandleAsync(client));
                _handlers[handler] = 0;
                _ = handler.ContinueWith(finished => _handlers.TryRemove(finished, out _), TaskScheduler.Default);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException)
        {
        }
    }

    private sealed record Head(string Method, string Target, List<KeyValuePair<string, string>> Headers, byte[] Remainder)
    {
        public string? Header(string name) => Headers.FirstOrDefault(pair => pair.Key.Equals(name, StringComparison.OrdinalIgnoreCase)).Value;
    }

    private async Task HandleAsync(TcpClient client)
    {
        using (client)
        {
            try
            {
                client.ReceiveTimeout = client.SendTimeout = 30_000;
                await using var stream = client.GetStream();
                using var reading = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                reading.CancelAfter(RequestReadTimeout);
                var head = await ReadHeadAsync(stream, reading.Token);
                if (head is null)
                {
                    await RefuseEarlyAsync(client, stream, 400, "invalid_request_error", "The request could not be read.");
                    return;
                }

                // Who is asking is decided from the headers alone: a body is never read for a caller without the token.
                if (!IsAuthorized(head))
                {
                    Count("refused_auth");
                    await RefuseEarlyAsync(client, stream, 401, "authentication_error", "The credential was not accepted.");
                    return;
                }

                var route = Route(head);
                if (route is null)
                {
                    Count("refused_request");
                    await RefuseEarlyAsync(client, stream, 404, "not_found_error", "This endpoint is not available.");
                    return;
                }

                var body = await ReadBodyAsync(stream, head, reading.Token);
                if (body is null)
                {
                    Count("refused_request");
                    await RefuseEarlyAsync(client, stream, 413, "request_too_large", "The request body is too large.");
                    return;
                }

                await ForwardAsync(stream, head, route, body);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
            {
            }
            finally
            {
                try { _connections.Release(); }
                catch (ObjectDisposedException) { }
            }
        }
    }

    private sealed record GatewayRoute(string Remainder, string Query, bool IsModelCall);

    private GatewayRoute? Route(Head head)
    {
        var target = head.Target;
        var queryAt = target.IndexOf('?');
        var path = queryAt < 0 ? target : target[..queryAt];
        var query = queryAt < 0 ? string.Empty : target[queryAt..];
        if (path.Contains("..", StringComparison.Ordinal) || path.Contains("//", StringComparison.Ordinal)) return null;
        if (_basePath.Length > 0)
        {
            if (!path.StartsWith(_basePath, StringComparison.Ordinal)) return null;
            path = path[_basePath.Length..];
        }

        var model = _upstream.Family == CliGatewayFamily.Anthropic
            ? path is "/v1/messages" or "/messages"
            : path is "/responses" or "/chat/completions";
        if (model) return head.Method == "POST" ? new GatewayRoute(path, query, true) : null;
        // Read-only endpoints that make no model call and are never metered.
        var passive = _upstream.Family == CliGatewayFamily.Anthropic
            ? head.Method == "POST" && path is "/v1/messages/count_tokens" or "/messages/count_tokens"
            : head.Method == "GET" && path == "/models";
        return passive ? new GatewayRoute(path, query, false) : null;
    }

    private bool IsAuthorized(Head head)
    {
        var presented = new List<string>();
        if (head.Header("x-api-key") is { } key) presented.Add(key.Trim());
        if (head.Header("api-key") is { } azure) presented.Add(azure.Trim());
        if (head.Header("authorization") is { } auth && auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
            presented.Add(auth["Bearer ".Length..].Trim());
        var expected = SHA256.HashData(Encoding.UTF8.GetBytes(Token));
        var ok = false;
        foreach (var value in presented)
            ok |= CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(value)), expected);
        return ok;
    }

    private static async Task<Head?> ReadHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new List<byte>();
        var chunk = new byte[4096];
        var end = -1;
        while (end < 0)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) return null;
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            end = IndexOfHeaderEnd(buffer);
            if (end < 0 && buffer.Count > MaxHeaderBytes) return null;
        }

        if (end > MaxHeaderBytes) return null;
        var lines = Encoding.ASCII.GetString(buffer.GetRange(0, end).ToArray()).Split("\r\n");
        var requestLine = lines[0].Split(' ');
        if (requestLine.Length < 3 || !requestLine[2].StartsWith("HTTP/1.", StringComparison.Ordinal)) return null;
        var headers = new List<KeyValuePair<string, string>>();
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            headers.Add(new(line[..colon].Trim(), line[(colon + 1)..].Trim()));
        }
        return new Head(requestLine[0], requestLine[1], headers, buffer.GetRange(end + 4, buffer.Count - end - 4).ToArray());
    }

    private static int IndexOfHeaderEnd(List<byte> buffer)
    {
        for (var i = 0; i + 3 < buffer.Count; i++)
            if (buffer[i] == '\r' && buffer[i + 1] == '\n' && buffer[i + 2] == '\r' && buffer[i + 3] == '\n') return i;
        return -1;
    }

    /// <summary>Reads the request body within the configured limit; <c>null</c> means it is over the limit or malformed.</summary>
    private async Task<byte[]?> ReadBodyAsync(NetworkStream stream, Head head, CancellationToken cancellationToken)
    {
        var max = (long)_options.MaxRequestBytes;
        var buffer = new List<byte>(head.Remainder);
        var chunk = new byte[8192];
        if (head.Header("transfer-encoding") is { } encoding)
        {
            if (!encoding.Equals("chunked", StringComparison.OrdinalIgnoreCase)) return null;
            while (true)
            {
                var state = TryDecodeChunked(buffer, max, out var decoded);
                if (state == ChunkState.Invalid) return null;
                if (state == ChunkState.Done) return decoded;
                if (buffer.Count > max * 2 + 1024) return null;
                var read = await stream.ReadAsync(chunk, cancellationToken);
                if (read == 0) return null;
                buffer.AddRange(chunk.AsSpan(0, read).ToArray());
            }
        }

        var lengthText = head.Header("content-length");
        if (lengthText is null) return [];
        if (!long.TryParse(lengthText, out var length) || length < 0 || length > max) return null;
        while (buffer.Count < length)
        {
            var read = await stream.ReadAsync(chunk, cancellationToken);
            if (read == 0) return null;
            buffer.AddRange(chunk.AsSpan(0, read).ToArray());
        }
        return buffer.GetRange(0, (int)length).ToArray();
    }

    private enum ChunkState { NeedMore, Done, Invalid }

    private static ChunkState TryDecodeChunked(List<byte> buffer, long max, out byte[]? body)
    {
        body = null;
        var result = new List<byte>();
        var position = 0;
        while (true)
        {
            var lineEnd = -1;
            for (var i = position; i + 1 < buffer.Count; i++)
                if (buffer[i] == '\r' && buffer[i + 1] == '\n') { lineEnd = i; break; }
            if (lineEnd < 0) return ChunkState.NeedMore;
            var sizeText = Encoding.ASCII.GetString(buffer.GetRange(position, lineEnd - position).ToArray());
            var semicolon = sizeText.IndexOf(';');
            if (semicolon >= 0) sizeText = sizeText[..semicolon];
            if (!int.TryParse(sizeText.Trim(), System.Globalization.NumberStyles.HexNumber, null, out var size) || size < 0) return ChunkState.Invalid;
            position = lineEnd + 2;
            if (size == 0)
            {
                body = result.ToArray();
                return ChunkState.Done;
            }
            if (result.Count + (long)size > max) return ChunkState.Invalid;
            if (buffer.Count < position + size + 2) return ChunkState.NeedMore;
            result.AddRange(buffer.GetRange(position, size));
            position += size + 2;
        }
    }

    /// <summary>The conservative upper bound for one call: its declared output allowance plus an input estimate of its size divided by four.</summary>
    internal static long AdmissionBound(byte[] body)
    {
        var (output, input) = AdmissionParts(body);
        return output + input;
    }

    /// <summary>The two parts of <see cref="AdmissionBound"/>: the declared output allowance and the input estimate (the body divided by four).</summary>
    internal static (long Output, long Input) AdmissionParts(byte[] body)
    {
        long declared = UndeclaredOutputTokens;
        try
        {
            if (JsonNode.Parse(body) is JsonObject request)
                foreach (var name in new[] { "max_tokens", "max_output_tokens", "max_completion_tokens" })
                    if (request[name] is JsonValue value && value.TryGetValue<long>(out var tokens) && tokens > 0)
                    {
                        declared = tokens;
                        break;
                    }
        }
        catch (JsonException)
        {
        }
        return (declared, (body.Length + 3) / 4);
    }

    /// <summary>The model a request names (<c>model</c> next to <c>max_tokens</c>), or <c>null</c>.</summary>
    internal static string? ModelOf(byte[] body)
    {
        try
        {
            return JsonNode.Parse(body) is JsonObject request && request["model"] is JsonValue value && value.TryGetValue<string>(out var model)
                && !string.IsNullOrWhiteSpace(model) ? model : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The most one call can cost under <paramref name="pricing"/>: the output allowance and the input estimate at the dearest rate (a tier included).</summary>
    internal static decimal UsdBound(byte[] body, ModelPricing pricing)
    {
        var (output, input) = AdmissionParts(body);
        var inputRate = Math.Max(pricing.PricePer1MInput, pricing.Tiers?.Select(tier => tier.PricePer1MInput).DefaultIfEmpty(0m).Max() ?? 0m);
        var outputRate = Math.Max(pricing.PricePer1MOutput, pricing.Tiers?.Select(tier => tier.PricePer1MOutput).DefaultIfEmpty(0m).Max() ?? 0m);
        return (input * inputRate + output * outputRate) / 1_000_000m;
    }

    private async Task ForwardAsync(NetworkStream stream, Head head, GatewayRoute route, byte[] body)
    {
        // The wait for an upstream slot belongs to this request; the admission is decided after it, on the latest usage.
        try { await _concurrency.WaitAsync(_lifetime.Token); }
        catch (OperationCanceledException) { return; }
        long bound = 0;
        decimal boundUsd = 0m;
        ModelPricing? priced = null;
        var admitted = false;
        var metered = false;
        try
        {
            if (route.IsModelCall)
            {
                bound = AdmissionBound(body);
                // A USD allowance is enforced like the token one: the call is admitted only when its priced bound fits in what is left.
                if (_usage.RemainingUsd is not null)
                {
                    var model = ModelOf(body) ?? _usage.Route?.Model;
                    priced = model is null || _price is null ? null : await _price(model, _lifetime.Token);
                    if (priced is null)
                    {
                        if (_unpricedPolicy == UnpricedModelPolicy.Block)
                        {
                            Count("refused_unpriced");
                            _usage.MarkLimitReached();
                            await WriteSimpleAsync(stream, 429, _upstream.Family == CliGatewayFamily.Anthropic ? "rate_limit_error" : "insufficient_quota",
                                "The attempt's USD allowance cannot be checked: the model has no price.");
                            return;
                        }

                        if (Interlocked.Exchange(ref _warnedUnpriced, 1) == 0)
                        {
                            _logger?.LogWarning(
                                "The model {Model} has no price, so the attempt's USD allowance cannot meter it (Lari:Billing:UnpricedModelPolicy is Warn); its calls are admitted by the token allowance only.",
                                model);
                        }
                    }
                    else
                    {
                        boundUsd = UsdBound(body, priced);
                    }
                }

                var refusal = TryAdmit(bound, boundUsd);
                if (refusal is not null)
                {
                    Count("refused_budget");
                    // The attempt cannot continue within its allowance: the process is stopped and the run ends as budget exceeded.
                    _usage.MarkLimitReached();
                    await WriteSimpleAsync(stream, 429, _upstream.Family == CliGatewayFamily.Anthropic ? "rate_limit_error" : "insufficient_quota", refusal);
                    return;
                }
                admitted = true;
            }

            using var request = BuildUpstreamRequest(head, route, body);
            HttpResponseMessage response;
            try
            {
                response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, _lifetime.Token);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or OperationCanceledException)
            {
                if (_lifetime.IsCancellationRequested) return;
                Count("upstream_error");
                await WriteSimpleAsync(stream, 502, "api_error", "The upstream provider could not be reached.");
                return;
            }

            using (response)
            {
                var status = (int)response.StatusCode;
                var failed = status >= 400;
                // A refused or failed call consumed nothing; a call that succeeded is metered even when the CLI hangs up mid-stream.
                metered = route.IsModelCall && !failed;
                var meter = metered ? new GatewayUsageMeter(_upstream.Family, response.Content.Headers.ContentType?.MediaType == "text/event-stream") : null;
                try
                {
                    await RelayAsync(stream, response, meter, () =>
                    {
                        if (!admitted) return;
                        Settle(bound, boundUsd, priced, meter);
                        admitted = false;
                    });
                }
                finally
                {
                    if (admitted)
                    {
                        Settle(bound, boundUsd, priced, meter);
                        admitted = false;
                    }
                }
                Count(failed ? "upstream_error" : "forwarded");
            }
        }
        finally
        {
            if (admitted) Release(bound, boundUsd);
            try { _concurrency.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private HttpRequestMessage BuildUpstreamRequest(Head head, GatewayRoute route, byte[] body)
    {
        var baseText = _upstream.BaseUri.GetLeftPart(UriPartial.Path).TrimEnd('/');
        var request = new HttpRequestMessage(new HttpMethod(head.Method), baseText + route.Remainder + route.Query);
        if (body.Length > 0 || head.Method == "POST")
            request.Content = new ByteArrayContent(body);
        foreach (var (name, value) in head.Headers)
        {
            if (NotForwarded.Contains(name)) continue;
            if (name.StartsWith("content-", StringComparison.OrdinalIgnoreCase))
            {
                request.Content?.Headers.TryAddWithoutValidation(name, value);
                continue;
            }
            request.Headers.TryAddWithoutValidation(name, value);
        }
        var (credentialName, prefix) = CliGatewayRouting.CredentialHeader(_upstream.Provider);
        request.Headers.TryAddWithoutValidation(credentialName, prefix + _upstream.ApiKey);
        // The usage in the response has to be readable, so the upstream answers uncompressed.
        request.Headers.TryAddWithoutValidation("Accept-Encoding", "identity");
        return request;
    }

    private async Task RelayAsync(NetworkStream stream, HttpResponseMessage response, GatewayUsageMeter? meter, Action? beforeEnd = null)
    {
        var head = new StringBuilder();
        var status = (int)response.StatusCode;
        head.Append("HTTP/1.1 ").Append(status).Append(' ').Append(string.IsNullOrEmpty(response.ReasonPhrase) ? Reason(status) : response.ReasonPhrase).Append("\r\n");
        foreach (var header in response.Headers.Concat(response.Content.Headers))
        {
            if (NotReturned.Contains(header.Key)) continue;
            foreach (var value in header.Value) head.Append(header.Key).Append(": ").Append(value.Replace("\r", " ").Replace("\n", " ")).Append("\r\n");
        }
        head.Append("Transfer-Encoding: chunked\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _lifetime.Token);

        await using var upstream = await response.Content.ReadAsStreamAsync(_lifetime.Token);
        var chunk = new byte[8192];
        while (true)
        {
            var read = await upstream.ReadAsync(chunk, _lifetime.Token);
            if (read == 0) break;
            // What is read is handed to the CLI at once, so a stream stays a stream; the meter only looks at the same bytes.
            meter?.Feed(chunk.AsSpan(0, read));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(read.ToString("x") + "\r\n"), _lifetime.Token);
            await stream.WriteAsync(chunk.AsMemory(0, read), _lifetime.Token);
            await stream.WriteAsync("\r\n"u8.ToArray(), _lifetime.Token);
        }
        // The whole body has been read: the call is settled before the CLI can see that the response is complete, so the
        // next call it makes is admitted against the usage of this one.
        beforeEnd?.Invoke();
        await stream.WriteAsync("0\r\n\r\n"u8.ToArray(), _lifetime.Token);
    }

    /// <summary>Admits a call when its token bound and, with a USD allowance, its USD bound fit in what is left; null when admitted, otherwise the refusal text.</summary>
    private string? TryAdmit(long bound, decimal boundUsd)
    {
        lock (_gate)
        {
            if (_usage.Remaining is { } remaining && bound > remaining - _reserved) return "The attempt's token allowance does not cover this call.";
            if (_usage.RemainingUsd is { } remainingUsd && boundUsd > remainingUsd - _reservedUsd) return "The attempt's USD allowance does not cover this call.";
            _reserved += bound;
            _reservedUsd += boundUsd;
            return null;
        }
    }

    private void Release(long bound, decimal boundUsd)
    {
        lock (_gate)
        {
            _reserved -= bound;
            _reservedUsd -= boundUsd;
        }
    }

    /// <summary>Adds what the call used to the attempt: the reported usage, or the bound it was admitted under when none could be read.</summary>
    private void Settle(long bound, decimal boundUsd, ModelPricing? priced, GatewayUsageMeter? meter)
    {
        var reported = meter?.Result();
        var measured = reported is not null;
        if (meter is not null && reported is null)
        {
            _logger?.LogWarning("The metering gateway could not read usage from a response. Family={Family}", _upstream.Family);
            reported = new TokenUsage((int)Math.Min(int.MaxValue, bound), 0);
            _usage.MarkEstimated();
        }
        lock (_gate)
        {
            if (reported is not null) _usage.Report(reported);
            // The real cost of the response from the usage it reported; a response whose usage could not be read is booked at the bound it was admitted under.
            if (priced is not null && meter is not null) _usage.ReportCost(measured ? _costs.Calculate(reported!, priced) : boundUsd);
            _reserved -= bound;
            _reservedUsd -= boundUsd;
        }
        if (_usage.LimitExceeded) _usage.MarkLimitReached();
    }

    private void Count(string outcome) => LariDiagnostics.RecordCliGatewayRequest(_kind, outcome);

    private async Task WriteSimpleAsync(NetworkStream stream, int status, string errorType, string message)
    {
        var payload = Encoding.UTF8.GetBytes(_upstream.Family == CliGatewayFamily.Anthropic
            ? new JsonObject { ["type"] = "error", ["error"] = new JsonObject { ["type"] = errorType, ["message"] = message } }.ToJsonString()
            : new JsonObject { ["error"] = new JsonObject { ["message"] = message, ["type"] = errorType, ["code"] = errorType } }.ToJsonString());
        var head = $"HTTP/1.1 {status} {Reason(status)}\r\nConnection: close\r\nContent-Type: application/json\r\nContent-Length: {payload.Length}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), _lifetime.Token);
        await stream.WriteAsync(payload, _lifetime.Token);
    }

    /// <summary>
    /// Answers a request whose body was not read. The answer is sent first and the connection is half-closed, then a bounded amount
    /// of what the client is still sending is discarded, so the client sees the status instead of a connection reset.
    /// </summary>
    private async Task RefuseEarlyAsync(TcpClient client, NetworkStream stream, int status, string errorType, string message)
    {
        await WriteSimpleAsync(stream, status, errorType, message);
        try
        {
            client.Client.Shutdown(SocketShutdown.Send);
            using var drain = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            drain.CancelAfter(TimeSpan.FromSeconds(1));
            var sink = new byte[8192];
            long discarded = 0;
            while (discarded < 256 * 1024)
            {
                var read = await stream.ReadAsync(sink, drain.Token);
                if (read == 0) break;
                discarded += read;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException or SocketException)
        {
        }
    }

    private static string Reason(int status) => status switch
    {
        200 => "OK", 400 => "Bad Request", 401 => "Unauthorized", 404 => "Not Found", 413 => "Payload Too Large",
        429 => "Too Many Requests", 502 => "Bad Gateway", _ => "Status"
    };

    /// <summary>Stops the gateway and releases its resources.</summary>
    public async ValueTask DisposeAsync()
    {
        // No new connections, then a bounded wait for the calls in flight so their usage is still counted; only then is
        // everything that is still running cancelled.
        _listener.Stop();
        try { await Task.WhenAll(_handlers.Keys).WaitAsync(ShutdownGrace); }
        catch (Exception) { }
        await _lifetime.CancelAsync();
        try { await _accept; } catch (OperationCanceledException) { }
        try { await Task.WhenAll(_handlers.Keys).WaitAsync(ShutdownGrace); }
        catch (Exception) { }
        _lifetime.Dispose();
        _concurrency.Dispose();
        _connections.Dispose();
    }
}

/// <summary>
/// Reads the usage a model response reports while the response passes through: the JSON body of a plain response, or the
/// <c>data:</c> events of a stream (the last value of each field wins, so Anthropic's early input count and later output count combine).
/// </summary>
internal sealed class GatewayUsageMeter(CliGatewayFamily family, bool stream)
{
    private readonly Decoder _decoder = Encoding.UTF8.GetDecoder();
    private readonly StringBuilder _line = new();
    private readonly MemoryStream _body = new();
    private bool _overflow;
    private bool _seen;
    private int? _input, _output, _cacheRead, _cacheWrite, _cacheWrite1h, _reasoning;
    private bool _includesCache;

    public void Feed(ReadOnlySpan<byte> bytes)
    {
        if (!stream)
        {
            if (_body.Length + bytes.Length > 8 * 1024 * 1024) _overflow = true;
            else _body.Write(bytes);
            return;
        }

        var chars = new char[_decoder.GetCharCount(bytes, flush: false)];
        var count = _decoder.GetChars(bytes, chars, flush: false);
        for (var i = 0; i < count; i++)
        {
            if (chars[i] == '\n')
            {
                ReadLine(_line.ToString());
                _line.Clear();
            }
            else if (_line.Length < 4 * 1024 * 1024) _line.Append(chars[i]);
        }
    }

    private void ReadLine(string line)
    {
        line = line.TrimEnd('\r');
        if (!line.StartsWith("data:", StringComparison.Ordinal)) return;
        var data = line[5..].Trim();
        if (data.Length == 0 || data == "[DONE]") return;
        ReadJson(data);
    }

    private void ReadJson(string json)
    {
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root) return;
            // The shapes: a plain response or chat chunk (usage), Anthropic message_start (message.usage), message_delta (usage),
            // and an OpenAI Responses event (response.usage).
            foreach (var holder in new JsonNode?[] { root, root["message"], root["response"] })
                if (holder?["usage"] is JsonObject usage) Apply(usage);
        }
        catch (JsonException)
        {
        }
    }

    private static int? Int(JsonObject node, string name) =>
        node[name] is JsonValue value && value.TryGetValue<long>(out var number) && number >= 0 ? (int)Math.Min(int.MaxValue, number) : null;

    private void Apply(JsonObject usage)
    {
        var input = Int(usage, "input_tokens") ?? Int(usage, "prompt_tokens");
        var output = Int(usage, "output_tokens") ?? Int(usage, "completion_tokens");
        if (input is null && output is null) return;
        _seen = true;
        if (input is not null) _input = input;
        if (output is not null) _output = output;
        if (Int(usage, "cache_read_input_tokens") is { } read) { _cacheRead = read; _includesCache = true; }
        if (Int(usage, "cache_creation_input_tokens") is { } write) { _cacheWrite = write; _includesCache = true; }
        if (usage["cache_creation"] is JsonObject creation && Int(creation, "ephemeral_1h_input_tokens") is { } hour) _cacheWrite1h = hour;
        foreach (var details in new[] { "input_tokens_details", "prompt_tokens_details" })
            if (usage[details] is JsonObject d && Int(d, "cached_tokens") is { } cached) _cacheRead = cached;
        foreach (var details in new[] { "output_tokens_details", "completion_tokens_details" })
            if (usage[details] is JsonObject d && Int(d, "reasoning_tokens") is { } reasoning) _reasoning = reasoning;
    }

    /// <summary>The usage the response reported, or <c>null</c> when none could be read.</summary>
    public TokenUsage? Result()
    {
        if (!stream)
        {
            if (_overflow) return null;
            ReadJson(Encoding.UTF8.GetString(_body.ToArray()));
        }
        else if (_line.Length > 0) ReadLine(_line.ToString());
        if (!_seen) return null;
        var input = _input ?? 0;
        var cacheRead = _cacheRead;
        // OpenAI counts the cached part inside the input; bill it once, at its own rate. Anthropic reports it separately.
        if (family == CliGatewayFamily.OpenAi && !_includesCache && cacheRead is { } cached)
        {
            cached = Math.Min(cached, input);
            input -= cached;
            cacheRead = cached;
        }
        return new TokenUsage(input, _output ?? 0, cacheRead, _cacheWrite, _reasoning, _cacheWrite1h);
    }
}
