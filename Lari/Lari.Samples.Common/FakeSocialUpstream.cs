using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lari.Samples.Common;

/// <summary>The social networks <see cref="FakeSocialUpstream"/> imitates.</summary>
public enum FakeSocialPlatform
{
    /// <summary>Facebook Page feed posts through the Graph API.</summary>
    Meta,

    /// <summary>LinkedIn UGC text posts.</summary>
    LinkedIn,

    /// <summary>X posts.</summary>
    X,

    /// <summary>YouTube resumable video upload.</summary>
    YouTube,

    /// <summary>TikTok video init, chunk upload and status fetch.</summary>
    TikTok
}

/// <summary>One request the fake upstream received. The body is decoded as UTF-8 and may be truncated for binary uploads.</summary>
/// <param name="Platform">The platform the path belongs to, or null for an unknown path.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="PathAndQuery">The path and query string.</param>
/// <param name="Headers">The request headers (case-insensitive).</param>
/// <param name="Body">The body as text.</param>
/// <param name="IdempotencyKey">The value of the idempotency header, when one was sent.</param>
/// <param name="Replayed">True when the answer was replayed from an earlier request with the same key.</param>
/// <param name="StatusCode">The status code returned.</param>
public sealed record FakeUpstreamRequest(
    FakeSocialPlatform? Platform,
    string Method,
    string PathAndQuery,
    IReadOnlyDictionary<string, string> Headers,
    string Body,
    string? IdempotencyKey,
    bool Replayed,
    int StatusCode);

/// <summary>A failure to inject into the next matching requests. See <see cref="FakeSocialUpstream.InjectFailure"/>.</summary>
/// <param name="Platform">Only requests of this platform match; null matches every platform.</param>
/// <param name="Kind">What goes wrong.</param>
/// <param name="StatusCode">For <see cref="FakeFailureKind.Status"/> and <see cref="FakeFailureKind.AfterEffect"/>, the status to return (429 or 5xx).</param>
/// <param name="RetryAfterSeconds">Sent as a <c>Retry-After</c> header when set.</param>
/// <param name="Times">How many matching publish requests fail before the rule is spent.</param>
/// <param name="OnUpload">
/// When true the rule matches the video upload request of YouTube or TikTok (the <c>PUT</c> that follows the request that
/// created the item) and not the request that creates it. The item then already exists upstream when the upload fails.
/// </param>
public sealed record FakeFailure(
    FakeSocialPlatform? Platform = null,
    FakeFailureKind Kind = FakeFailureKind.Status,
    int StatusCode = 429,
    int? RetryAfterSeconds = null,
    int Times = 1,
    bool OnUpload = false);

/// <summary>The way an injected failure shows up.</summary>
public enum FakeFailureKind
{
    /// <summary>The request is rejected with the status code and has no effect.</summary>
    Status,

    /// <summary>The request has its effect (a post is created) and then the response is an error: the caller cannot tell whether it worked.</summary>
    AfterEffect,

    /// <summary>The request is held open until the client gives up, to exercise client timeouts. It has no effect.</summary>
    Timeout
}

/// <summary>
/// A tiny stand-in for the publishing APIs of Meta, LinkedIn, X, YouTube and TikTok, served by Kestrel on loopback
/// at an ephemeral port. Point an adapter's <c>ApiBaseUrl</c> at <see cref="BaseAddress"/>.
/// </summary>
/// <remarks>
/// It implements only what a publish-then-poll example needs: Meta <c>POST /{v}/{page}/feed</c> and
/// <c>GET /{v}/{post}</c>; LinkedIn <c>POST /v2/ugcPosts</c> and <c>GET /v2/ugcPosts/{id}</c>; X <c>POST /2/tweets</c>
/// and <c>GET /2/tweets/{id}</c>; YouTube resumable <c>POST /upload/youtube/v3/videos</c>, <c>PUT /upload/session/{id}</c>
/// and <c>GET /youtube/v3/videos</c>; TikTok <c>POST /v2/post/publish/(inbox/)video/init/</c>, <c>PUT /upload/tiktok/{id}</c>
/// and <c>POST /v2/post/publish/status/fetch/</c>. Facebook Reels, Instagram, photo uploads and scheduling are not served
/// (the path answers 404 and is recorded). Which adapter flows accept a plain <c>http</c> loopback address, and which
/// insist on <c>https</c> (for example the TikTok upload URL check), is confirmed per example; where an adapter refuses,
/// use the handler route of <c>FakeHttpMessageHandler</c> in <c>Lari.AI.Testing.Http</c> instead.
/// <para>
/// Idempotency: a request that carries <c>Idempotency-Key</c> or <c>X-Lari-Idempotency-Key</c> and creates something is
/// answered with the original response when the key was seen before, and counts one effect, as long as
/// <see cref="HonourIdempotency"/> is true for its platform (the default, kept for the tests of this fake). None of the
/// five real platforms is documented to deduplicate by such a header, so an example that wants to be faithful sets it to
/// false and shows the duplicate a retry causes.
/// </para>
/// </remarks>
public sealed class FakeSocialUpstream : IAsyncDisposable
{
    private readonly WebApplication _app;
    private readonly object _gate = new();
    private readonly List<FakeUpstreamRequest> _requests = [];
    private readonly List<(FakeFailure Rule, int Remaining)> _failures = [];
    private readonly Dictionary<string, CachedResponse> _replay = new(StringComparer.Ordinal);
    private readonly HashSet<FakeSocialPlatform> _notHonoured = [];
    private readonly List<string> _effects = [];
    private readonly Dictionary<string, string> _statusById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, FakeSocialPlatform> _platformById = new(StringComparer.Ordinal);
    private int _counter;

    private FakeSocialUpstream(WebApplication app, Uri baseAddress)
    {
        _app = app;
        BaseAddress = baseAddress;
    }

    /// <summary>The loopback address, for example <c>http://127.0.0.1:53211/</c>.</summary>
    public Uri BaseAddress { get; }

    /// <summary>Every request received, in order (a snapshot).</summary>
    public IReadOnlyList<FakeUpstreamRequest> Requests
    {
        get
        {
            lock (_gate)
            {
                return _requests.ToArray();
            }
        }
    }

    /// <summary>The ids of everything created upstream, in order. A replayed request does not add to it.</summary>
    public IReadOnlyList<string> Effects
    {
        get
        {
            lock (_gate)
            {
                return _effects.ToArray();
            }
        }
    }

    /// <summary>The number of upstream effects (created posts or videos).</summary>
    public int EffectCount
    {
        get
        {
            lock (_gate)
            {
                return _effects.Count;
            }
        }
    }

    /// <summary>Starts a server on <c>127.0.0.1</c> with an ephemeral port over plain <c>http</c>.</summary>
    public static Task<FakeSocialUpstream> StartAsync(CancellationToken cancellationToken = default)
        => StartCoreAsync(useHttps: false, cancellationToken);

    /// <summary>
    /// Starts the same server over <c>https</c> with a throwaway self-signed certificate (created in memory, valid for
    /// <c>127.0.0.1</c>, never written to disk and never installed in a certificate store). Some adapters insist on
    /// <c>https</c> for the upload addresses they are given (TikTok, YouTube), so their flows can only run against this
    /// form. A client must be told to accept the certificate: use <see cref="IsTrustedCertificate"/> in the client's
    /// certificate validation callback, for that client only.
    /// </summary>
    public static Task<FakeSocialUpstream> StartHttpsAsync(CancellationToken cancellationToken = default)
        => StartCoreAsync(useHttps: true, cancellationToken);

    /// <summary>The certificate of an <c>https</c> upstream, or null for <c>http</c>.</summary>
    public System.Security.Cryptography.X509Certificates.X509Certificate2? Certificate { get; private set; }

    /// <summary>True when <paramref name="certificate"/> is this upstream's own certificate (same thumbprint).</summary>
    public bool IsTrustedCertificate(System.Security.Cryptography.X509Certificates.X509Certificate? certificate)
        => Certificate is not null
            && certificate is not null
            && string.Equals(
                new System.Security.Cryptography.X509Certificates.X509Certificate2(certificate).Thumbprint,
                Certificate.Thumbprint,
                StringComparison.OrdinalIgnoreCase);

    private static async Task<FakeSocialUpstream> StartCoreAsync(bool useHttps, CancellationToken cancellationToken)
    {
        var builder = WebApplication.CreateSlimBuilder();
        System.Security.Cryptography.X509Certificates.X509Certificate2? certificate = null;
        if (useHttps)
        {
            certificate = CreateLoopbackCertificate();
            builder.WebHost.UseKestrelHttpsConfiguration();
            builder.WebHost.ConfigureKestrel(kestrel => kestrel.ConfigureHttpsDefaults(https => https.ServerCertificate = certificate));
            builder.WebHost.UseUrls("https://127.0.0.1:0");
        }
        else
        {
            builder.WebHost.UseUrls("http://127.0.0.1:0");
        }

        builder.Logging.ClearProviders();
        var app = builder.Build();
        var upstream = new Holder();
        app.Run(context => upstream.Instance!.HandleAsync(context));
        await app.StartAsync(cancellationToken).ConfigureAwait(false);
        var address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
        var instance = new FakeSocialUpstream(app, new Uri(address.EndsWith('/') ? address : address + "/")) { Certificate = certificate };
        upstream.Instance = instance;
        return instance;
    }

    private static System.Security.Cryptography.X509Certificates.X509Certificate2 CreateLoopbackCertificate()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest(
            "CN=lari-sample-fake-upstream", key, System.Security.Cryptography.HashAlgorithmName.SHA256,
            System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var names = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509EnhancedKeyUsageExtension(
            [new System.Security.Cryptography.Oid("1.3.6.1.5.5.7.3.1")], critical: false));
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(1));
        // Round trip through PFX so the private key is usable by every platform's TLS stack.
        return System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            ephemeral.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
    }

    /// <summary>Sets whether requests of <paramref name="platform"/> are deduplicated by idempotency key (default true).</summary>
    public FakeSocialUpstream HonourIdempotency(FakeSocialPlatform platform, bool honour)
    {
        lock (_gate)
        {
            if (honour)
            {
                _notHonoured.Remove(platform);
            }
            else
            {
                _notHonoured.Add(platform);
            }
        }

        return this;
    }

    /// <summary>Makes the next <see cref="FakeFailure.Times"/> matching publish requests fail as described.</summary>
    public FakeSocialUpstream InjectFailure(FakeFailure failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        ArgumentOutOfRangeException.ThrowIfLessThan(failure.Times, 1);
        lock (_gate)
        {
            _failures.Add((failure, failure.Times));
        }

        return this;
    }

    /// <summary>Sets the status the upstream reports for a created item: <c>published</c> (default), <c>processing</c> or <c>failed</c>.</summary>
    public FakeSocialUpstream SetStatus(string id, string status)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(status);
        lock (_gate)
        {
            _statusById[id] = status;
        }

        return this;
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync().ConfigureAwait(false);
        await _app.DisposeAsync().ConfigureAwait(false);
        // Releases the throwaway private key of an https upstream; nothing is left in a certificate store.
        Certificate?.Dispose();
    }

    private sealed class Holder
    {
        public FakeSocialUpstream? Instance { get; set; }
    }

    private sealed record CachedResponse(int Status, string Body, string ContentType, Dictionary<string, string> Headers);

    private async Task HandleAsync(HttpContext context)
    {
        var request = context.Request;
        using var buffer = new MemoryStream();
        await request.Body.CopyToAsync(buffer, context.RequestAborted).ConfigureAwait(false);
        var bodyBytes = buffer.ToArray();
        var body = Encoding.UTF8.GetString(bodyBytes, 0, Math.Min(bodyBytes.Length, 4096));
        var path = request.Path.Value ?? "/";
        var method = request.Method.ToUpperInvariant();
        var platform = Classify(method, path);
        var key = request.Headers["Idempotency-Key"].FirstOrDefault() ?? request.Headers["X-Lari-Idempotency-Key"].FirstOrDefault();
        var headers = request.Headers.ToDictionary(
            pair => pair.Key, pair => pair.Value.ToString(), StringComparer.OrdinalIgnoreCase);
        // Never keep a credential in the recorded request.
        foreach (var secret in headers.Keys.Where(k => k.Equals("Authorization", StringComparison.OrdinalIgnoreCase)).ToList())
        {
            headers[secret] = "<redacted>";
        }

        var isCreate = platform is not null && IsCreate(method, path);
        var isUpload = platform is not null && IsUpload(method, path);
        CachedResponse response;
        var replayed = false;
        FakeFailure? failure = null;
        if (isCreate || isUpload)
        {
            lock (_gate)
            {
                failure = TakeFailure(platform!.Value, isUpload);
            }
        }

        if (failure is { Kind: FakeFailureKind.Timeout })
        {
            Record(platform, method, request, headers, body, key, false, 504);
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The client gave up, which is the point.
            }

            return;
        }

        if (failure is { Kind: FakeFailureKind.Status })
        {
            response = ErrorResponse(failure);
        }
        else if (isCreate && key is not null && IsHonoured(platform!.Value)
            && TryGetReplay(platform.Value, key, out var cached))
        {
            response = cached;
            replayed = true;
        }
        else
        {
            response = Serve(method, path, request.QueryString.Value ?? string.Empty, body, platform);
            if (failure is { Kind: FakeFailureKind.AfterEffect })
            {
                if (isCreate && key is not null && IsHonoured(platform!.Value))
                {
                    lock (_gate)
                    {
                        _replay[ReplayKey(platform.Value, key)] = response;
                    }
                }

                response = ErrorResponse(failure);
            }
            else if (isCreate && key is not null && response.Status is >= 200 and < 300 && IsHonoured(platform!.Value))
            {
                lock (_gate)
                {
                    _replay[ReplayKey(platform.Value, key)] = response;
                }
            }
        }

        Record(platform, method, request, headers, body, key, replayed, response.Status);
        context.Response.StatusCode = response.Status;
        foreach (var header in response.Headers)
        {
            context.Response.Headers[header.Key] = header.Value;
        }

        if (response.Body.Length > 0)
        {
            context.Response.ContentType = response.ContentType;
            await context.Response.WriteAsync(response.Body, context.RequestAborted).ConfigureAwait(false);
        }
    }

    private void Record(
        FakeSocialPlatform? platform, string method, HttpRequest request, IReadOnlyDictionary<string, string> headers,
        string body, string? key, bool replayed, int status)
    {
        lock (_gate)
        {
            _requests.Add(new FakeUpstreamRequest(
                platform, method, request.Path + request.QueryString, headers, body, key, replayed, status));
        }
    }

    private bool IsHonoured(FakeSocialPlatform platform)
    {
        lock (_gate)
        {
            return !_notHonoured.Contains(platform);
        }
    }

    private static string ReplayKey(FakeSocialPlatform platform, string key) => $"{platform}:{key}";

    private bool TryGetReplay(FakeSocialPlatform platform, string key, out CachedResponse cached)
    {
        lock (_gate)
        {
            return _replay.TryGetValue(ReplayKey(platform, key), out cached!);
        }
    }

    private FakeFailure? TakeFailure(FakeSocialPlatform platform, bool forUpload)
    {
        for (var i = 0; i < _failures.Count; i++)
        {
            var (rule, remaining) = _failures[i];
            if ((rule.Platform is not null && rule.Platform != platform) || rule.OnUpload != forUpload)
            {
                continue;
            }

            if (remaining <= 1)
            {
                _failures.RemoveAt(i);
            }
            else
            {
                _failures[i] = (rule, remaining - 1);
            }

            return rule;
        }

        return null;
    }

    private static CachedResponse ErrorResponse(FakeFailure failure)
    {
        var headers = new Dictionary<string, string>();
        if (failure.RetryAfterSeconds is { } seconds)
        {
            headers["Retry-After"] = seconds.ToString(CultureInfo.InvariantCulture);
        }

        return new CachedResponse(
            failure.StatusCode,
            JsonSerializer.Serialize(new { error = new { message = "injected failure", code = failure.StatusCode } }),
            "application/json",
            headers);
    }

    private static FakeSocialPlatform? Classify(string method, string path)
    {
        if (path.StartsWith("/v2/ugcPosts", StringComparison.Ordinal))
        {
            return FakeSocialPlatform.LinkedIn;
        }

        if (path.StartsWith("/2/tweets", StringComparison.Ordinal))
        {
            return FakeSocialPlatform.X;
        }

        if (path.StartsWith("/upload/youtube/", StringComparison.Ordinal)
            || path.StartsWith("/upload/session/", StringComparison.Ordinal)
            || path.StartsWith("/youtube/v3/", StringComparison.Ordinal))
        {
            return FakeSocialPlatform.YouTube;
        }

        if (path.StartsWith("/v2/post/publish/", StringComparison.Ordinal)
            || path.StartsWith("/upload/tiktok/", StringComparison.Ordinal))
        {
            return FakeSocialPlatform.TikTok;
        }

        if (path.Length > 1 && path[1] == 'v' && char.IsDigit(path.ElementAtOrDefault(2)))
        {
            return FakeSocialPlatform.Meta;
        }

        return null;
    }

    private static bool IsUpload(string method, string path)
        => method == "PUT"
            && (path.StartsWith("/upload/tiktok/", StringComparison.Ordinal) || path.StartsWith("/upload/session/", StringComparison.Ordinal));

    private static bool IsCreate(string method, string path)
        => method == "POST"
            && (path.EndsWith("/feed", StringComparison.Ordinal)
                || path == "/v2/ugcPosts"
                || path == "/2/tweets"
                || path == "/upload/youtube/v3/videos"
                || path.StartsWith("/v2/post/publish/", StringComparison.Ordinal) && path.Contains("/init/", StringComparison.Ordinal));

    private CachedResponse Serve(string method, string path, string query, string body, FakeSocialPlatform? platform)
    {
        var segments = path.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        switch (platform)
        {
            case FakeSocialPlatform.Meta when method == "POST" && segments is [_, var page, "feed"]:
            {
                var id = Create($"{page}_{NextNumber():D4}", FakeSocialPlatform.Meta);
                return Json(200, new { id });
            }

            case FakeSocialPlatform.Meta when method == "GET" && segments.Length == 2:
            {
                var id = segments[1];
                return StatusKnown(id)
                    ? Json(200, new { id, is_published = StatusOf(id) == "published", permalink_url = $"https://social.example/{id}" })
                    : NotFound();
            }

            case FakeSocialPlatform.LinkedIn when method == "POST" && path == "/v2/ugcPosts":
            {
                var id = Create($"urn:li:share:{7000000000000000000L + NextNumber()}", FakeSocialPlatform.LinkedIn);
                return new CachedResponse(201, string.Empty, "application/json", new Dictionary<string, string> { ["x-restli-id"] = id });
            }

            case FakeSocialPlatform.LinkedIn when method == "GET" && segments.Length == 3:
            {
                var id = Uri.UnescapeDataString(segments[2]);
                return StatusKnown(id)
                    ? Json(200, new { id, lifecycleState = StatusOf(id) == "published" ? "PUBLISHED" : "DRAFT" })
                    : NotFound();
            }

            case FakeSocialPlatform.X when method == "POST" && path == "/2/tweets":
            {
                var id = Create((1900000000000000000L + NextNumber()).ToString(CultureInfo.InvariantCulture), FakeSocialPlatform.X);
                return Json(201, new { data = new { id, text = ReadText(body) } });
            }

            case FakeSocialPlatform.X when method == "GET" && segments.Length == 3:
                return StatusKnown(segments[2]) ? Json(200, new { data = new { id = segments[2] } }) : NotFound();

            case FakeSocialPlatform.YouTube when method == "POST" && path == "/upload/youtube/v3/videos":
            {
                var id = Create($"fakevid{NextNumber():D4}x"[..11], FakeSocialPlatform.YouTube);
                return new CachedResponse(200, string.Empty, "application/json", new Dictionary<string, string>
                {
                    ["Location"] = new Uri(BaseAddress, $"upload/session/{id}").ToString()
                });
            }

            case FakeSocialPlatform.YouTube when method == "PUT" && segments is ["upload", "session", var videoId]:
                return Json(200, new { id = videoId });

            case FakeSocialPlatform.YouTube when method == "GET" && path == "/youtube/v3/videos":
            {
                var id = System.Web.HttpUtility.ParseQueryString(query)["id"] ?? string.Empty;
                if (!StatusKnown(id))
                {
                    return Json(200, new { items = Array.Empty<object>() });
                }

                var status = StatusOf(id) switch { "published" => "processed", "failed" => "failed", _ => "uploading" };
                return Json(200, new { items = new[] { new { id, status = new { uploadStatus = status } } } });
            }

            case FakeSocialPlatform.TikTok when method == "POST" && path.Contains("/init/", StringComparison.Ordinal):
            {
                var id = Create($"v_pub_file~v2-1.{NextNumber():D6}", FakeSocialPlatform.TikTok);
                return Json(200, new
                {
                    data = new { publish_id = id, upload_url = new Uri(BaseAddress, $"upload/tiktok/{Uri.EscapeDataString(id)}").ToString() },
                    error = new { code = "ok", message = string.Empty }
                });
            }

            case FakeSocialPlatform.TikTok when method == "PUT" && path.StartsWith("/upload/tiktok/", StringComparison.Ordinal):
                return new CachedResponse(201, string.Empty, "application/json", []);

            case FakeSocialPlatform.TikTok when method == "POST" && path == "/v2/post/publish/status/fetch/":
            {
                var id = ReadString(body, "publish_id") ?? string.Empty;
                if (!StatusKnown(id))
                {
                    return NotFound();
                }

                var status = StatusOf(id) switch
                {
                    "published" => "PUBLISH_COMPLETE",
                    "failed" => "FAILED",
                    _ => "PROCESSING_UPLOAD"
                };
                return Json(200, new { data = new { status }, error = new { code = "ok", message = string.Empty } });
            }

            default:
                return NotFound();
        }
    }

    private int NextNumber() => Interlocked.Increment(ref _counter);

    private string Create(string id, FakeSocialPlatform platform)
    {
        lock (_gate)
        {
            _effects.Add(id);
            _platformById[id] = platform;
            _statusById[id] = "published";
        }

        return id;
    }

    private bool StatusKnown(string id)
    {
        lock (_gate)
        {
            return _statusById.ContainsKey(id);
        }
    }

    private string StatusOf(string id)
    {
        lock (_gate)
        {
            return _statusById.GetValueOrDefault(id, "published");
        }
    }

    private static CachedResponse Json(int status, object value)
        => new(status, JsonSerializer.Serialize(value), "application/json", []);

    private static CachedResponse NotFound()
        => new(404, JsonSerializer.Serialize(new { error = new { message = "not found", code = 404 } }), "application/json", []);

    private static string? ReadText(string body) => ReadString(body, "text");

    private static string? ReadString(string body, string property)
    {
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
