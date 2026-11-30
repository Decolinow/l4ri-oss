using System.Globalization;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.MuseTalk.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.MuseTalk.Media;

/// <summary>
/// Builds the MuseTalk client. The service address, key, size limits and model are fixed by the host options; a tenant can only
/// tune the timeout, poll interval, maximum duration and frame rate.
/// </summary>
/// <param name="httpClientFactory">Supplies the named <see cref="HttpClient"/> of the provider.</param>
/// <param name="hostOptions">The host options; defaults are used when it is <see langword="null"/>.</param>
public sealed class MuseTalkTalkingAvatarClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<MuseTalkOptions>? hostOptions = null) : ITalkingAvatarGenerationClientFactory
{
    private readonly MuseTalkOptions _hostOptions = hostOptions?.Value ?? new MuseTalkOptions();

    /// <inheritdoc />
    public string ModuleName => MuseTalkMediaServiceExtensions.ModuleName;

    /// <inheritdoc />
    public ITalkingAvatarGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = BuildOptions(config, _hostOptions);
        return new MuseTalkTalkingAvatarClient(options, httpClientFactory.CreateClient(MuseTalkMediaServiceExtensions.HttpClientName));
    }

    internal static MuseTalkOptions BuildOptions(IReadOnlyDictionary<string, string> config, MuseTalkOptions host)
        => new()
        {
            // The host pins the inference endpoint and authentication. Tenant settings can only tune work limits.
            BaseUrl = host.BaseUrl,
            ApiKey = host.ApiKey,
            TimeoutSeconds = Positive(config, "TimeoutSeconds", host.TimeoutSeconds),
            PollIntervalSeconds = Positive(config, "PollIntervalSeconds", host.PollIntervalSeconds),
            MaxDurationSeconds = Positive(config, "MaxDurationSeconds", host.MaxDurationSeconds),
            FramesPerSecond = Positive(config, "FramesPerSecond", host.FramesPerSecond),
            MaxInputBytes = host.MaxInputBytes,
            MaxResultBytes = host.MaxResultBytes,
            ModelId = host.ModelId
        };

    private static int Positive(IReadOnlyDictionary<string, string> config, string key, int fallback)
        => config.TryGetValue(key, out var raw)
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value)
            && value > 0
                ? value
                : fallback;
}
