using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using ImageMagick;
using Lari.AI.Core.Agents.Ports;
using Lari.AI.Imaging.Magick;
using Lari.AI.Core.Conversations.Domain;
using Lari.AI.Core.Conversations.Ports;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Core.Runs.Domain;
using Lari.AI.Core.Runs.Ports;
using Lari.AI.Core.UserMedia.Ports;
using Lari.AI.Storage.Images;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Lari.AI.Api.Tests;

/// <summary>
/// Chat image attachments through the real host: the upload route (type by bytes, size, dimensions, animation, metadata, quota, rate
/// limit), the <c>imageUpload</c> flag of the chat limits, and <c>mediaIds</c> on run creation (owner and tenant checks, the reference the
/// agent gets, the media block that the model reads and the person's history does not show).
/// </summary>
public sealed class CoreApiChatImageJourneyTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"l4ri-chat-image-{Guid.NewGuid():N}");

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private CoreApiFactory Host(RecordingChatClient? chat = null, params (string Key, string Value)[] settings)
        => new()
        {
            Settings = new Dictionary<string, string?>(
                settings.Select(s => new KeyValuePair<string, string?>(s.Key, s.Value))
                    .Append(new("Modules:storage:local:RootPath", _root))
                    .Append(new("Modules:openrouter:ApiKey", "test-only-fake-key"))
                    .Append(new("Modules:openrouter:Model", "vendor/test-model"))),
            TestServiceConfiguration = chat is null ? null : services =>
            {
                services.RemoveAll<IChatClientProvider>();
                services.AddSingleton<IChatClientProvider>(new FixedProvider(chat));
            },
        };

    private static byte[] Image(MagickFormat format, uint width = 320, uint height = 320, Action<MagickImage>? tweak = null, bool noise = true)
    {
        using var image = new MagickImage(new MagickColor("#3366cc"), width, height);
        if (noise)
        {
            image.AddNoise(NoiseType.Gaussian);
        }

        tweak?.Invoke(image);
        image.Format = format;
        return image.ToByteArray();
    }

    private static MultipartFormDataContent Form(byte[] bytes, string fileName = "photo.png", string contentType = "image/png")
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        return new MultipartFormDataContent { { file, "file", fileName } };
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> UploadAsync(HttpClient client, byte[] bytes, string fileName = "photo.png", string contentType = "image/png")
    {
        using var response = await client.PostAsync("/api/lari/media/uploads", Form(bytes, fileName, contentType), Ct);
        var text = await response.Content.ReadAsStringAsync(Ct);
        return (response.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    private static async Task<string> UserIdAsync(HttpClient client)
    {
        using var me = JsonDocument.Parse(await client.GetStringAsync("/api/auth/me", Ct));
        return me.RootElement.EnumerateObject().First(p => p.Name.Equals("userId", StringComparison.OrdinalIgnoreCase)).Value.GetString()!;
    }

    [Fact]
    public async Task TheHostTurnsImageUploadOn_AndTheChatLimitsSayWhatItAccepts()
    {
        await using var factory = Host(settings: ("Lari:UserMedia:MaxImageBytes", "2097152"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        using var limits = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/lari/chat/limits", Ct));

        var upload = limits.RootElement.GetProperty("imageUpload");
        Assert.True(upload.GetProperty("enabled").GetBoolean());
        Assert.Equal(2097152, upload.GetProperty("maxBytes").GetInt64());
        Assert.Equal(["image/png", "image/jpeg", "image/webp"], upload.GetProperty("contentTypes").EnumerateArray().Select(e => e.GetString()).ToArray());
        Assert.IsType<MagickUserImageSanitizer>(factory.Services.GetRequiredService<IUserImageSanitizer>());
    }

    [Fact]
    public async Task AValidImage_IsStoredWithoutItsMetadata_AndOnlyItsOwnerReadsIt()
    {
        await using var factory = Host();
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        await using var otherTenant = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);
        var source = Image(MagickFormat.Png, 400, 300, image => image.SetAttribute("comment", "SECRET-GPS-TEXT"));
        Assert.True(source.AsSpan().IndexOf("SECRET-GPS-TEXT"u8) >= 0);

        var (status, body) = await UploadAsync(owner.Client, source, "family-holiday.png");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("image", body.GetProperty("kind").GetString());
        Assert.Equal("image/png", body.GetProperty("contentType").GetString());
        Assert.Equal(400, body.GetProperty("width").GetInt32());
        Assert.Equal(300, body.GetProperty("height").GetInt32());
        Assert.True(body.GetProperty("expiresAt").GetDateTimeOffset() > DateTimeOffset.UtcNow.AddDays(6));
        var mediaId = body.GetProperty("mediaId").GetString()!;

        using var content = await owner.Client.GetAsync($"/api/lari/media/{mediaId}/content", Ct);
        var stored = await content.Content.ReadAsByteArrayAsync(Ct);
        Assert.Equal(stored.Length, body.GetProperty("sizeBytes").GetInt64());
        Assert.True(stored.AsSpan().IndexOf("SECRET-GPS-TEXT"u8) < 0);
        Assert.Equal(UserImageFormat.Png, UserImageInspector.Inspect(stored).Format);
        // The file name of the user never reaches the stored record or the list.
        using var list = JsonDocument.Parse(await owner.Client.GetStringAsync("/api/lari/media", Ct));
        var item = Assert.Single(list.RootElement.EnumerateArray());
        Assert.Equal("chat-upload", item.GetProperty("source").GetString());
        Assert.Equal(400, item.GetProperty("width").GetInt32());
        Assert.DoesNotContain("family-holiday", list.RootElement.GetRawText(), StringComparison.Ordinal);

        using var foreign = await otherTenant.Client.GetAsync($"/api/lari/media/{mediaId}/content", Ct);
        Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    [Fact]
    public async Task APngThatIsNotAnImage_AndOtherFormats_AreRefusedByTheirBytes()
    {
        await using var factory = Host();
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var (textStatus, text) = await UploadAsync(tenant.Client, Encoding.UTF8.GetBytes("<script>alert(1)</script>"), "evil.png", "image/png");
        var (gifStatus, gif) = await UploadAsync(tenant.Client, Image(MagickFormat.Gif), "photo.png", "image/png");
        var (emptyStatus, _) = await UploadAsync(tenant.Client, [], "empty.png");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, textStatus);
        Assert.Equal("image_type_not_supported", text.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, gifStatus);
        Assert.Equal("image_type_not_supported", gif.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, emptyStatus);
        using var list = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/lari/media", Ct));
        Assert.Empty(list.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task Size_Dimensions_Trailing_Data_And_Animation_AreRefused()
    {
        await using var factory = Host(settings: ("Lari:UserMedia:MaxImageBytes", "200000"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);

        var huge = Image(MagickFormat.Png, 1500, 1500);
        Assert.True(huge.Length > 200000);
        var (sizeStatus, size) = await UploadAsync(tenant.Client, huge);
        var (smallStatus, small) = await UploadAsync(tenant.Client, Image(MagickFormat.Png, 200, 900, noise: false));
        var (longStatus, tooLong) = await UploadAsync(tenant.Client, Image(MagickFormat.Jpeg, 4100, 300, noise: false));
        var (trailingStatus, trailing) = await UploadAsync(tenant.Client, Image(MagickFormat.Png, noise: false).Concat("HIDDEN"u8.ToArray()).ToArray());
        using var frames = new MagickImageCollection();
        foreach (var color in new[] { "#cc3333", "#33cc33" })
        {
            frames.Add(new MagickImage(new MagickColor(color), 300, 300) { AnimationDelay = 10 });
        }

        var (animatedStatus, animated) = await UploadAsync(tenant.Client, frames.ToByteArray(MagickFormat.WebP), "a.webp", "image/webp");

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, sizeStatus);
        Assert.Equal("image_too_large", size.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, smallStatus);
        Assert.Equal("image_dimensions", small.GetProperty("code").GetString());
        Assert.Equal(256, small.GetProperty("minShortSide").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, longStatus);
        Assert.Equal("image_dimensions", tooLong.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, trailingStatus);
        Assert.Equal("image_trailing_data", trailing.GetProperty("code").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, animatedStatus);
        Assert.Equal("image_animated", animated.GetProperty("code").GetString());
    }

    [Fact]
    public async Task TheQuota_AnswersWith413_AndNothingIsStored()
    {
        await using var factory = Host(settings: ("Lari:UserMedia:MaxItemsPerUser", "1"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var first = await UploadAsync(tenant.Client, Image(MagickFormat.Png));
        Assert.Equal(HttpStatusCode.OK, first.Status);

        var (status, body) = await UploadAsync(tenant.Client, Image(MagickFormat.Jpeg));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, status);
        Assert.Equal("user_media_quota_exceeded", body.GetProperty("code").GetString());
        Assert.Equal("items", body.GetProperty("limit").GetString());
        using var list = JsonDocument.Parse(await tenant.Client.GetStringAsync("/api/lari/media", Ct));
        Assert.Single(list.RootElement.EnumerateArray());
    }

    [Fact]
    public async Task TheUploadRoute_HasItsOwnRateLimit_PerUser()
    {
        await using var factory = Host(settings: ("Lari:UserMedia:MaxItemsPerUser", "100"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var image = Image(MagickFormat.Jpeg, 256, 256);
        var statuses = new List<HttpStatusCode>();
        for (var attempt = 0; attempt < 11; attempt++)
        {
            statuses.Add((await UploadAsync(tenant.Client, image, "p.jpg", "image/jpeg")).Status);
        }

        Assert.Equal(10, statuses.Count(status => status == HttpStatusCode.OK));
        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[^1]);
        // The documents route has a separate window: it is not exhausted by the image uploads.
        using var runs = await tenant.Client.GetAsync("/api/lari/runs", Ct);
        Assert.Equal(HttpStatusCode.OK, runs.StatusCode);
    }

    [Fact]
    public async Task MediaIds_AreCheckedAgainstTheCaller_AndTheAgentGetsReferencesNotBytes()
    {
        var chat = new RecordingChatClient();
        await using var factory = Host(chat);
        await using var owner = await CoreApiTestTenant.CreateAsync(factory);
        await using var otherTenant = await CoreApiTestTenant.CreateAdditionalAsync(factory, owner);
        var upload = await UploadAsync(owner.Client, Image(MagickFormat.Png, 640, 480));
        var mediaId = upload.Body.GetProperty("mediaId").GetString()!;

        // Someone else's id, an unknown id and too many ids are all refused with 400 and write nothing.
        async Task<(HttpStatusCode, string)> Start(HttpClient client, object[] ids, string input = "describe it")
        {
            using var response = await client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input, mediaIds = ids }, Ct);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
            return (response.StatusCode, body.RootElement.TryGetProperty("code", out var code) ? code.GetString()! : body.RootElement.GetRawText());
        }

        Assert.Equal((HttpStatusCode.BadRequest, "media_not_found"), await Start(otherTenant.Client, [mediaId]));
        Assert.Equal((HttpStatusCode.BadRequest, "media_not_found"), await Start(owner.Client, ["00000000000000000000000000000000"]));
        Assert.Equal((HttpStatusCode.BadRequest, "media_limit_exceeded"), await Start(owner.Client, ["a", "b", "c", "d", "e"]));
        using var none = JsonDocument.Parse(await owner.Client.GetStringAsync("/api/lari/sessions", Ct));
        Assert.Empty(none.RootElement.EnumerateArray());

        // The owner's own image works, even as the only content of the message.
        using var created = await owner.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "", mediaIds = new[] { mediaId, mediaId } }, Ct);
        Assert.True(created.StatusCode == HttpStatusCode.OK, await created.Content.ReadAsStringAsync(Ct));
        using var run = JsonDocument.Parse(await created.Content.ReadAsStringAsync(Ct));
        var runId = new AgentRunId(run.RootElement.GetProperty("runId").GetGuid());
        var sessionId = run.RootElement.GetProperty("sessionId").GetGuid();
        var stored = await WaitForTerminalAsync(factory, runId);

        var reference = Assert.Single(stored.MediaReferences);
        Assert.Equal((mediaId, "image", "image/png", 640, 480), (reference.MediaId, reference.Kind, reference.ContentType, reference.Width, reference.Height));
        var references = factory.Services.GetRequiredService<IRunMediaReferences>();
        Assert.Equal(mediaId, (await references.FindAsync("default", runId, mediaId, Ct))!.MediaId);
        Assert.Null(await references.FindAsync("default", runId, "someone-elses-media", Ct));

        // The model reads references rather than bytes; the visible user message carries the attachment metadata.
        Assert.Contains(chat.UserTexts, text => text.Contains("--- ATTACHED MEDIA", StringComparison.Ordinal) && text.Contains(mediaId, StringComparison.Ordinal) && text.Contains("640x480", StringComparison.Ordinal));
        Assert.All(chat.AllContents, content => Assert.False(content is DataContent or UriContent, "the bytes must not reach the model"));
        var messages = await factory.Services.GetRequiredService<IChatMessageStore>().GetHistoryAsync(sessionId, "default", cancellationToken: Ct);
        Assert.Single(messages, message => ChatMessageKinds.IsMediaContext(message));
        using var history = JsonDocument.Parse(await owner.Client.GetStringAsync($"/api/lari/sessions/{sessionId}/history", Ct));
        Assert.DoesNotContain("ATTACHED MEDIA", history.RootElement.GetRawText(), StringComparison.Ordinal);
        var userTurn = Assert.Single(history.RootElement.EnumerateArray(), item => item.GetProperty("role").GetString() == "user");
        var part = Assert.Single(userTurn.GetProperty("mediaParts").EnumerateArray());
        Assert.Equal(mediaId, part.GetProperty("mediaId").GetString());
        Assert.Equal("image", part.GetProperty("kind").GetString());
        Assert.Equal(640, part.GetProperty("width").GetInt32());
        var store = factory.Services.GetRequiredService<IUserMediaStore>();
        using var textRunResponse = await owner.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, sessionId, input = "Describe this image", mediaIds = new[] { mediaId } }, Ct);
        Assert.True(textRunResponse.IsSuccessStatusCode, await textRunResponse.Content.ReadAsStringAsync(Ct));
        using var textRun = JsonDocument.Parse(await textRunResponse.Content.ReadAsStringAsync(Ct));
        await WaitForTerminalAsync(factory, new AgentRunId(textRun.RootElement.GetProperty("runId").GetGuid()));
        using var withText = JsonDocument.Parse(await owner.Client.GetStringAsync($"/api/lari/sessions/{sessionId}/history", Ct));
        var textTurn = Assert.Single(withText.RootElement.EnumerateArray(), item => item.GetProperty("role").GetString() == "user" && item.GetProperty("content").GetString() == "Describe this image");
        Assert.Equal(mediaId, Assert.Single(textTurn.GetProperty("mediaParts").EnumerateArray()).GetProperty("mediaId").GetString());
        Assert.True(await store.DeleteAsync("default", await UserIdAsync(owner.Client), mediaId, Ct));
        using var afterDelete = JsonDocument.Parse(await owner.Client.GetStringAsync($"/api/lari/sessions/{sessionId}/history", Ct));
        var deletedTurn = Assert.Single(afterDelete.RootElement.EnumerateArray(), item => item.GetProperty("role").GetString() == "user" && item.GetProperty("content").GetString() == "");
        Assert.Equal("deleted", Assert.Single(deletedTurn.GetProperty("mediaParts").EnumerateArray()).GetProperty("state").GetString());

        // A record already purged after its tombstone period is still reported as expired once the part's own expiry has passed.
        var purged = new MediaPart("purged-media", MediaPartKind.Image, "image/png", 10, DateTimeOffset.UtcNow.AddDays(-40));
        await factory.Services.GetRequiredService<IChatMessageStore>().AddAsync(new ChatMessageRecord(Guid.NewGuid(), sessionId, ChatRole.User, DateTimeOffset.UtcNow)
        {
            TenantId = "default",
            Content = "old picture",
            Metadata = new Dictionary<string, string> { [ChatMessageKinds.MediaPartsKey] = MediaPart.Serialize([purged]) }
        }, Ct);
        using var afterPurge = JsonDocument.Parse(await owner.Client.GetStringAsync($"/api/lari/sessions/{sessionId}/history", Ct));
        var purgedTurn = Assert.Single(afterPurge.RootElement.EnumerateArray(), item => item.GetProperty("content").GetString() == "old picture");
        Assert.Equal("expired", Assert.Single(purgedTurn.GetProperty("mediaParts").EnumerateArray()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task ADeletedImage_IsRefusedAtRunCreation()
    {
        await using var factory = Host(settings: ("Lari:UserMedia:RetentionDays", "1"));
        await using var tenant = await CoreApiTestTenant.CreateAsync(factory);
        var upload = await UploadAsync(tenant.Client, Image(MagickFormat.Png));
        var mediaId = upload.Body.GetProperty("mediaId").GetString()!;
        var store = factory.Services.GetRequiredService<IUserMediaStore>();
        var userId = await UserIdAsync(tenant.Client);
        Assert.True(await store.DeleteAsync(tenant.TenantId, userId, mediaId, Ct));

        using var response = await tenant.Client.PostAsJsonAsync("/api/lari/runs", new { useDefaultAgent = true, input = "x", mediaIds = new[] { mediaId } }, Ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(Ct));
        Assert.Equal("media_not_available", body.RootElement.GetProperty("code").GetString());
    }

    private static async Task<AgentRun> WaitForTerminalAsync(CoreApiFactory factory, AgentRunId runId)
    {
        var runStore = factory.Services.GetRequiredService<IRunStore>();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        while (true)
        {
            var run = await runStore.GetAsync(runId, "default", timeout.Token);
            if (run is not null && run.State is AgentRunState.Completed or AgentRunState.Failed or AgentRunState.Cancelled or AgentRunState.TimedOut)
            {
                return run;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(50), timeout.Token);
        }
    }

    private sealed class FixedProvider(RecordingChatClient client) : IChatClientProvider
    {
        public IChatClient? GetClient(string? name = null) => client;

        public IReadOnlyList<string> GetRegisteredClientNames() => ["openrouter"];

        public ValueTask<IChatClient?> GetClientAsync(string? name, string? tenantId, CancellationToken cancellationToken = default)
            => ValueTask.FromResult<IChatClient?>(client);
    }

    private sealed class RecordingChatClient : IChatClient
    {
        private readonly List<ChatMessage> _messages = [];

        public IReadOnlyList<string> UserTexts => Snapshot().Where(m => m.Role == ChatRole.User).Select(m => m.Text).ToArray();

        public IReadOnlyList<AIContent> AllContents => Snapshot().SelectMany(m => m.Contents).ToArray();

        private ChatMessage[] Snapshot()
        {
            lock (_messages)
            {
                return _messages.ToArray();
            }
        }

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
        {
            Record(messages);
            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "ok")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            Record(messages);
            await Task.Yield();
            yield return new ChatResponseUpdate(ChatRole.Assistant, "ok");
        }

        private void Record(IEnumerable<ChatMessage> messages)
        {
            lock (_messages)
            {
                _messages.AddRange(messages);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;

        public void Dispose()
        {
        }
    }
}
