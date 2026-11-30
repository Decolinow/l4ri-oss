using Lari.AI.Social.LinkedIn.Configuration;
using Lari.AI.Social.Meta.Configuration;
using Lari.AI.Social.TikTok.Configuration;
using Lari.AI.Social.X.Configuration;
using Lari.AI.Social.YouTube.Configuration;
using Lari.AI.Storage.Application;
using Lari.AI.Storage.Ports;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace Lari.AI.Social.Composition.Tests;

/// <summary>
/// The tuning keys of every social adapter are bound from <c>Modules:{module}:{Name}</c> with the <c>{MODULE}_{NAME}</c>
/// environment fallback, and a malformed or out-of-range value fails options validation with a message naming the key.
/// </summary>
public sealed class SocialOptionsBindingTests
{
    // module, key, environment name, a value that differs from the default, the number it parses to.
    public static TheoryData<string, string, string, string, long> NumericKeys =>
    new()
    {
        { "x", "RequestTimeoutSeconds", "X_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "linkedin", "RequestTimeoutSeconds", "LINKEDIN_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "youtube", "RequestTimeoutSeconds", "YOUTUBE_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "youtube", "UploadTimeoutSeconds", "YOUTUBE_UPLOAD_TIMEOUT_SECONDS", "7", 7 },
        { "meta", "RequestTimeoutSeconds", "META_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "meta", "ReelUploadTimeoutSeconds", "META_REEL_UPLOAD_TIMEOUT_SECONDS", "7", 7 },
        { "meta", "ReelSessionLifetimeHours", "META_REEL_SESSION_LIFETIME_HOURS", "5", 5 },
        { "meta", "PhotoUploadTimeoutSeconds", "META_PHOTO_UPLOAD_TIMEOUT_SECONDS", "9", 9 },
        { "meta", "MaxPhotoUploadBytes", "META_MAX_PHOTO_UPLOAD_BYTES", "1048576", 1_048_576 },
        { "instagram", "RequestTimeoutSeconds", "INSTAGRAM_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "instagram", "ContainerPollAttempts", "INSTAGRAM_CONTAINER_POLL_ATTEMPTS", "4", 4 },
        { "instagram", "ContainerPollIntervalSeconds", "INSTAGRAM_CONTAINER_POLL_INTERVAL_SECONDS", "2", 2 },
        { "tiktok", "ChunkSizeBytes", "TIKTOK_CHUNK_SIZE_BYTES", "8388608", 8_388_608 },
        { "tiktok", "RequestTimeoutSeconds", "TIKTOK_REQUEST_TIMEOUT_SECONDS", "3", 3 },
        { "tiktok", "UploadTimeoutSeconds", "TIKTOK_UPLOAD_TIMEOUT_SECONDS", "7", 7 },
    };

    public static TheoryData<string, string, string> BadValues =>
    new()
    {
        { "x", "RequestTimeoutSeconds", "abc" },
        { "x", "RequestTimeoutSeconds", "0" },
        { "x", "RequestTimeoutSeconds", "3601" },
        { "x", "RequestTimeoutSeconds", "-5" },
        { "linkedin", "RequestTimeoutSeconds", "fast" },
        { "youtube", "UploadTimeoutSeconds", "0" },
        { "youtube", "RequestTimeoutSeconds", "1.5" },
        { "meta", "ReelUploadTimeoutSeconds", "ten" },
        { "meta", "ReelSessionLifetimeHours", "0" },
        { "meta", "PhotoUploadTimeoutSeconds", "0" },
        { "meta", "MaxPhotoUploadBytes", "0" },
        { "meta", "MaxPhotoUploadBytes", "huge" },
        { "instagram", "ContainerPollAttempts", "0" },
        { "instagram", "ContainerPollIntervalSeconds", "x" },
        { "tiktok", "ChunkSizeBytes", "1048576" },
        { "tiktok", "ChunkSizeBytes", "67108865" },
        { "tiktok", "ChunkSizeBytes", "big" },
        { "tiktok", "UploadTimeoutSeconds", "0" },
    };

    [Theory]
    [MemberData(nameof(NumericKeys))]
    public void Module_key_reaches_the_options(string module, string key, string environment, string value, long expected)
    {
        Assert.NotEmpty(environment);
        var provider = Build(new() { [$"Modules:{module}:{key}"] = value });

        Assert.Equal(expected, ReadNumber(provider, module, key));
    }

    [Theory]
    [MemberData(nameof(NumericKeys))]
    public void Environment_name_is_the_fallback(string module, string key, string environment, string value, long expected)
    {
        var provider = Build(new() { [environment] = value });

        Assert.Equal(expected, ReadNumber(provider, module, key));
    }

    [Theory]
    [MemberData(nameof(NumericKeys))]
    public void Module_key_wins_over_the_environment_name(string module, string key, string environment, string value, long expected)
    {
        var provider = Build(new() { [$"Modules:{module}:{key}"] = value, [environment] = "11" });

        Assert.Equal(expected, ReadNumber(provider, module, key));
    }

    [Theory]
    [MemberData(nameof(BadValues))]
    public void Malformed_or_out_of_range_value_fails_validation_and_names_the_key(string module, string key, string value)
    {
        var provider = Build(new() { [$"Modules:{module}:{key}"] = value, [$"Modules:{module}:AccessToken"] = "secret-token-value" });

        var exception = Assert.Throws<OptionsValidationException>(() => ReadNumber(provider, module, key));

        Assert.Contains($"Modules:{module}:{key}", exception.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("secret-token-value", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Tiktok_flags_and_chunk_size_reach_the_options()
    {
        var provider = Build(new()
        {
            ["Modules:tiktok:ChunkSizeBytes"] = "8388608",
            ["Modules:tiktok:IdempotencyKeyHonoured"] = "true",
        });

        var options = provider.GetRequiredService<IOptions<TikTokOptions>>().Value;

        Assert.Equal(8_388_608, options.ChunkSizeBytes);
        Assert.True(options.IdempotencyKeyHonoured);
    }

    [Fact]
    public void Tiktok_idempotency_flag_falls_back_to_the_environment_name()
    {
        var provider = Build(new() { ["TIKTOK_IDEMPOTENCY_KEY_HONOURED"] = "true" });

        Assert.True(provider.GetRequiredService<IOptions<TikTokOptions>>().Value.IdempotencyKeyHonoured);
    }

    [Fact]
    public void Meta_reel_upload_by_url_flag_still_binds()
    {
        var provider = Build(new() { ["Modules:meta:ReelUploadViaFileUrl"] = "true" });

        Assert.True(provider.GetRequiredService<IOptions<MetaOptions>>().Value.ReelUploadViaFileUrl);
    }

    [Theory]
    [InlineData("Binary", FacebookPhotoUploadMode.Binary)]
    [InlineData("url", FacebookPhotoUploadMode.Url)]
    [InlineData("Auto", FacebookPhotoUploadMode.Auto)]
    public void Meta_photo_upload_mode_binds(string value, FacebookPhotoUploadMode expected)
    {
        var provider = Build(new() { ["Modules:meta:PhotoUploadMode"] = value });

        Assert.Equal(expected, provider.GetRequiredService<IOptions<MetaOptions>>().Value.PhotoUploadMode);
    }

    [Fact]
    public void Meta_photo_upload_mode_defaults_to_auto_and_falls_back_to_the_environment_name()
    {
        Assert.Equal(
            FacebookPhotoUploadMode.Auto, Build([]).GetRequiredService<IOptions<MetaOptions>>().Value.PhotoUploadMode);
        Assert.Equal(
            FacebookPhotoUploadMode.Binary,
            Build(new() { ["META_PHOTO_UPLOAD_MODE"] = "binary" }).GetRequiredService<IOptions<MetaOptions>>().Value.PhotoUploadMode);
    }

    [Fact]
    public void Meta_unknown_photo_upload_mode_fails_validation_and_names_the_key()
    {
        var provider = Build(new() { ["Modules:meta:PhotoUploadMode"] = "sideways" });

        var exception = Assert.Throws<OptionsValidationException>(
            () => provider.GetRequiredService<IOptions<MetaOptions>>().Value);

        Assert.Contains("Modules:meta:PhotoUploadMode", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void With_no_new_key_set_every_option_keeps_its_default()
    {
        var provider = Build([]);

        var x = provider.GetRequiredService<IOptions<XOptions>>().Value;
        var linkedIn = provider.GetRequiredService<IOptions<LinkedInOptions>>().Value;
        var youTube = provider.GetRequiredService<IOptions<YouTubeOptions>>().Value;
        var meta = provider.GetRequiredService<IOptions<MetaOptions>>().Value;
        var instagram = provider.GetRequiredService<IOptions<InstagramOptions>>().Value;
        var tikTok = provider.GetRequiredService<IOptions<TikTokOptions>>().Value;

        Assert.Equal(15, x.RequestTimeoutSeconds);
        Assert.Equal(15, linkedIn.RequestTimeoutSeconds);
        Assert.Equal((15, 300), (youTube.RequestTimeoutSeconds, youTube.UploadTimeoutSeconds));
        Assert.Equal((15, 600, 23, 30, 10), (meta.RequestTimeoutSeconds, meta.ReelUploadTimeoutSeconds, meta.ReelSessionLifetimeHours, meta.ReelPollAttempts, meta.ReelPollIntervalSeconds));
        Assert.Equal((15, 30, 10), (instagram.RequestTimeoutSeconds, instagram.ContainerPollAttempts, instagram.ContainerPollIntervalSeconds));
        Assert.Equal((10L * 1024 * 1024, false, 15, 300), (tikTok.ChunkSizeBytes, tikTok.IdempotencyKeyHonoured, tikTok.RequestTimeoutSeconds, tikTok.UploadTimeoutSeconds));
    }

    private static long ReadNumber(IServiceProvider provider, string module, string key) => (module, key) switch
    {
        ("x", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<XOptions>>().Value.RequestTimeoutSeconds,
        ("linkedin", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<LinkedInOptions>>().Value.RequestTimeoutSeconds,
        ("youtube", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<YouTubeOptions>>().Value.RequestTimeoutSeconds,
        ("youtube", "UploadTimeoutSeconds") => provider.GetRequiredService<IOptions<YouTubeOptions>>().Value.UploadTimeoutSeconds,
        ("meta", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<MetaOptions>>().Value.RequestTimeoutSeconds,
        ("meta", "ReelUploadTimeoutSeconds") => provider.GetRequiredService<IOptions<MetaOptions>>().Value.ReelUploadTimeoutSeconds,
        ("meta", "ReelSessionLifetimeHours") => provider.GetRequiredService<IOptions<MetaOptions>>().Value.ReelSessionLifetimeHours,
        ("meta", "PhotoUploadTimeoutSeconds") => provider.GetRequiredService<IOptions<MetaOptions>>().Value.PhotoUploadTimeoutSeconds,
        ("meta", "MaxPhotoUploadBytes") => provider.GetRequiredService<IOptions<MetaOptions>>().Value.MaxPhotoUploadBytes,
        ("instagram", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<InstagramOptions>>().Value.RequestTimeoutSeconds,
        ("instagram", "ContainerPollAttempts") => provider.GetRequiredService<IOptions<InstagramOptions>>().Value.ContainerPollAttempts,
        ("instagram", "ContainerPollIntervalSeconds") => provider.GetRequiredService<IOptions<InstagramOptions>>().Value.ContainerPollIntervalSeconds,
        ("tiktok", "ChunkSizeBytes") => provider.GetRequiredService<IOptions<TikTokOptions>>().Value.ChunkSizeBytes,
        ("tiktok", "RequestTimeoutSeconds") => provider.GetRequiredService<IOptions<TikTokOptions>>().Value.RequestTimeoutSeconds,
        ("tiktok", "UploadTimeoutSeconds") => provider.GetRequiredService<IOptions<TikTokOptions>>().Value.UploadTimeoutSeconds,
        _ => throw new ArgumentOutOfRangeException(nameof(key), $"{module}:{key}"),
    };

    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();
        services.AddSingleton<IStorageUsageResolver, UnusedStorageUsageResolver>();
        services.AddMeta(configuration);
        services.AddInstagram(configuration);
        services.AddTikTok(configuration);
        services.AddYouTube(configuration);
        services.AddLinkedIn(configuration);
        services.AddX(configuration);
        return services.BuildServiceProvider();
    }

    private sealed class UnusedStorageUsageResolver : IStorageUsageResolver
    {
        public Task<IObjectStorage> ResolveAsync(string usage, string tenantId, CancellationToken cancellationToken = default)
            => throw new NotSupportedException("The binding tests never resolve storage.");
    }
}
