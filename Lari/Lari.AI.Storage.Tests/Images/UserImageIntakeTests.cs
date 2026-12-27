using System.Security.Cryptography;
using Lari.AI.Core.UserMedia.Domain;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Configuration;
using Lari.AI.Storage.Images;
using Lari.AI.Storage.Infrastructure;
using Lari.AI.Storage.Ports;
using Lari.AI.Storage.Tests.Support;
using Xunit;

namespace Lari.AI.Storage.Tests.Images;

public sealed class UserImageIntakeTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    /// <summary>A sanitizer that returns a fixed replacement, and counts the calls: the point is what the intake does around it.</summary>
    private sealed class FakeSanitizer(byte[]? replacement = null, int? width = null, int? height = null) : IUserImageSanitizer
    {
        public int Calls { get; private set; }

        public Task<SanitizedImage> SanitizeAsync(ReadOnlyMemory<byte> source, UserImageFormat format, CancellationToken cancellationToken = default)
        {
            Calls++;
            var info = UserImageInspector.Inspect(source.Span);
            return Task.FromResult(new SanitizedImage(replacement ?? source.ToArray(), info.ContentType, width ?? info.Width, height ?? info.Height));
        }
    }

    private static (UserImageIntake Intake, ObjectStorageUserMediaStore Store, FakeSanitizer Sanitizer) Create(UserMediaOptions? options = null, IUserImageSanitizer? sanitizer = null)
    {
        options ??= new UserMediaOptions();
        var storage = new InMemoryObjectStorage("storage-inmemory");
        var store = new ObjectStorageUserMediaStore(
            new FixedStorageUsageResolver(storage),
            new InMemoryUserMediaRecordStore(),
            options,
            new HmacUserMediaTokenProtector(RandomNumberGenerator.GetBytes(32)),
            new ManualTimeProvider(new DateTimeOffset(2026, 12, 12, 10, 0, 0, TimeSpan.Zero)));
        sanitizer ??= new FakeSanitizer();
        return (new UserImageIntake(store, sanitizer, options), store, sanitizer as FakeSanitizer ?? new FakeSanitizer());
    }

    [Fact]
    public async Task A_valid_image_is_stored_for_its_owner_with_the_measured_size_and_the_chat_upload_source()
    {
        var (intake, store, _) = Create();

        var record = await intake.UploadAsync("t1", "alice", new MemoryStream(ImageBytes.Png(640, 480)), Ct);

        Assert.Equal("chat-upload", record.Source);
        Assert.Equal("image/png", record.ContentType);
        Assert.Equal((640, 480), (record.Width, record.Height));
        Assert.Equal("alice", record.OwnerUserId);
        Assert.NotNull(await store.GetRecordAsync("t1", "alice", record.MediaId, Ct));
        Assert.Null(await store.GetRecordAsync("t1", "bob", record.MediaId, Ct));
        Assert.Null(await store.GetRecordAsync("t2", "alice", record.MediaId, Ct));
    }

    [Fact]
    public async Task What_is_stored_is_the_re_encoded_file_not_the_upload()
    {
        var clean = ImageBytes.Png(300, 300);
        var original = ImageBytes.Png(300, 300, beforeEnd: bytes => ImageBytes.PngChunk(bytes, "tEXt", System.Text.Encoding.ASCII.GetBytes("Comment\0SECRET")));
        var (intake, store, _) = Create(sanitizer: new FakeSanitizer(clean, 300, 300));

        var record = await intake.UploadAsync("t1", "alice", new MemoryStream(original), Ct);

        Assert.Equal(clean.Length, record.SizeBytes);
        var read = await store.OpenReadAsync("t1", "alice", record.MediaId, null, Ct);
        using var copy = new MemoryStream();
        await read.Content!.CopyToAsync(copy, Ct);
        Assert.Equal(clean, copy.ToArray());
    }

    [Fact]
    public async Task The_size_limit_is_enforced_while_reading_and_nothing_is_stored()
    {
        var (intake, store, sanitizer) = Create(new UserMediaOptions { MaxImageBytes = 1000 });

        var refused = await Assert.ThrowsAsync<UserImageRejectedException>(
            () => intake.UploadAsync("t1", "alice", new MemoryStream(new byte[1001]), Ct));

        Assert.Equal(UserImageRejectedException.TooLarge, refused.Code);
        Assert.Equal(413, refused.StatusCode);
        Assert.Equal(0, sanitizer.Calls);
        Assert.Empty(await store.ListAsync("t1", "alice", Ct));
    }

    [Fact]
    public async Task A_file_at_exactly_the_limit_is_read()
    {
        var png = ImageBytes.Png(300, 300);
        var (intake, _, _) = Create(new UserMediaOptions { MaxImageBytes = png.Length });

        var record = await intake.UploadAsync("t1", "alice", new MemoryStream(png), Ct);

        Assert.Equal(png.Length, record.SizeBytes);
    }

    [Fact]
    public async Task A_png_that_is_not_an_image_is_refused_by_its_bytes_before_the_sanitizer()
    {
        var (intake, store, sanitizer) = Create();

        var refused = await Assert.ThrowsAsync<UserImageRejectedException>(
            () => intake.UploadAsync("t1", "alice", new MemoryStream(System.Text.Encoding.UTF8.GetBytes("not a picture, only named image.png")), Ct));

        Assert.Equal(UserImageRejectedException.TypeNotSupported, refused.Code);
        Assert.Equal(0, sanitizer.Calls);
        Assert.Empty(await store.ListAsync("t1", "alice", Ct));
    }

    [Fact]
    public async Task Animated_oversized_and_trailing_payload_images_are_refused_before_the_sanitizer()
    {
        var (intake, _, sanitizer) = Create();

        foreach (var (file, code) in new (byte[], string)[]
        {
            (ImageBytes.Png(400, 400, animated: true), UserImageRejectedException.Animated),
            (ImageBytes.Png(5000, 400), UserImageRejectedException.Dimensions),
            (ImageBytes.Jpeg(100, 100), UserImageRejectedException.Dimensions),
            (ImageBytes.WebP(400, 400, trailing: [1, 2, 3]), UserImageRejectedException.TrailingData),
        })
        {
            var refused = await Assert.ThrowsAsync<UserImageRejectedException>(() => intake.UploadAsync("t1", "alice", new MemoryStream(file), Ct));
            Assert.Equal(code, refused.Code);
        }

        Assert.Equal(0, sanitizer.Calls);
    }

    [Fact]
    public async Task A_sanitizer_that_cannot_decode_stores_nothing()
    {
        var (intake, store, _) = Create(sanitizer: new ThrowingSanitizer());

        await Assert.ThrowsAsync<UserImageRejectedException>(() => intake.UploadAsync("t1", "alice", new MemoryStream(ImageBytes.Png(400, 400)), Ct));

        Assert.Empty(await store.ListAsync("t1", "alice", Ct));
    }

    private sealed class ThrowingSanitizer : IUserImageSanitizer
    {
        public Task<SanitizedImage> SanitizeAsync(ReadOnlyMemory<byte> source, UserImageFormat format, CancellationToken cancellationToken = default)
            => throw new UserImageRejectedException(UserImageRejectedException.Malformed, "cannot decode");
    }

    [Fact]
    public async Task The_quota_stops_an_upload_and_leaves_the_earlier_ones()
    {
        var (intake, store, _) = Create(new UserMediaOptions { MaxItemsPerUser = 1 });
        await intake.UploadAsync("t1", "alice", new MemoryStream(ImageBytes.Png(400, 400)), Ct);

        var quota = await Assert.ThrowsAsync<UserMediaQuotaExceededException>(
            () => intake.UploadAsync("t1", "alice", new MemoryStream(ImageBytes.Png(400, 400)), Ct));

        Assert.Equal("items", quota.Limit);
        Assert.Single(await store.ListAsync("t1", "alice", Ct));
        // Another user is not affected.
        await intake.UploadAsync("t1", "bob", new MemoryStream(ImageBytes.Png(400, 400)), Ct);
    }
}
