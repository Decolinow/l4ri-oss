using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Lari.AI.Social.Domain;
using Lari.AI.Social.Meta.Application;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.Meta.Infrastructure;
using Lari.AI.Social.Meta.Ports;
using Lari.AI.Storage.Domain;
using Lari.AI.Storage.Ports;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Social.Meta.Tests.Application;

/// <summary>In-memory storage for the Facebook tests, with a settable public URL.</summary>
internal sealed class FakeFacebookStorage : IObjectStorage
{
    private readonly ConcurrentDictionary<string, StoredObject> _objects = new();

    public string? PublicUrl { get; set; }

    public int OpenReadCount { get; private set; }

    /// <summary>Every stream handed out by <see cref="OpenReadAsync"/>, so a test can assert it was disposed.</summary>
    public List<MemoryStream> OpenedStreams { get; } = [];

    public string ProviderName => "fake";

    public void Add(string key, string contentType, byte[] content)
        => _objects[key] = new StoredObject(key, content, contentType, content.Length);

    public Task<string> PutAsync(StoredObject obj, CancellationToken cancellationToken = default)
    {
        _objects[obj.Key] = obj;
        return Task.FromResult(obj.Key);
    }

    public Task<StoredObject?> GetAsync(string key, CancellationToken cancellationToken = default)
    {
        _objects.TryGetValue(key, out var obj);
        return Task.FromResult(obj);
    }

    public Task<bool> DeleteAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.TryRemove(key, out _));

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken = default)
        => Task.FromResult(_objects.ContainsKey(key));

    public Task<IReadOnlyCollection<string>> ListAsync(string? prefix = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyCollection<string>>(_objects.Keys.ToList());

    public Task<Stream?> OpenReadAsync(string key, CancellationToken cancellationToken = default)
    {
        OpenReadCount++;
        if (!_objects.TryGetValue(key, out var obj))
        {
            return Task.FromResult<Stream?>(null);
        }

        var stream = new MemoryStream(obj.Content);
        OpenedStreams.Add(stream);
        return Task.FromResult<Stream?>(stream);
    }

    public Task<string?> TryGetPublicUrlAsync(string key, TimeSpan expiresIn, CancellationToken cancellationToken = default)
        => Task.FromResult(PublicUrl);
}

/// <summary>Builds a Facebook adapter over a fake HTTP handler and a fake storage. No network, no real token.</summary>
internal sealed class FacebookHarness
{
    public const string Token = "secret-page-token-123";
    public const string TenantId = "tenant-a";

    public FacebookHarness(
        Func<HttpRequestMessage, HttpResponseMessage> responder,
        MetaOptions? options = null,
        IFacebookReelSessionStore? sessions = null)
    {
        Handler = new FakeHttpMessageHandler(responder);
        Storage = new FakeFacebookStorage { PublicUrl = "https://cdn.example.com/signed/asset" };
        Resolver = new RecordingStorageUsageResolver((TenantId, Storage));
        Options = options ?? new MetaOptions
        {
            AccessToken = Token,
            PageId = "100000000000001",
            ReelPollAttempts = 3,
            ReelPollIntervalSeconds = 0,
        };
        Sessions = sessions ?? new InMemoryFacebookReelSessionStore();
        Client = new MetaGraphApiClient(
            new HttpClient(Handler) { BaseAddress = new Uri("https://graph.facebook.com") },
            Microsoft.Extensions.Options.Options.Create(Options),
            reelSessions: Sessions);
        Adapter = new MetaContentPublishingAdapter(Client, storageResolver: Resolver);
    }

    public FakeHttpMessageHandler Handler { get; }

    public FakeFacebookStorage Storage { get; }

    public RecordingStorageUsageResolver Resolver { get; }

    public MetaOptions Options { get; }

    public IFacebookReelSessionStore Sessions { get; }

    public MetaGraphApiClient Client { get; }

    public MetaContentPublishingAdapter Adapter { get; }

    public IReadOnlyList<RecordedRequest> Requests => Handler.Requests;

    public static HttpResponseMessage Ok(string json) => HttpResponses.Json(HttpStatusCode.OK, json);

    public static PublishableContent Content(
        string caption = "Caption",
        IReadOnlyList<string>? media = null,
        string? idempotencyKey = "idem-1",
        params (string Key, string Value)[] metadata)
        => new(
            "facebook",
            caption,
            media ?? [],
            PlatformMetadata: metadata.Length == 0 ? null : metadata.ToDictionary(entry => entry.Key, entry => entry.Value),
            IdempotencyKey: idempotencyKey,
            TenantId: TenantId);

    public static JsonElement Json(RecordedRequest request) => JsonDocument.Parse(request.Body).RootElement;
}
