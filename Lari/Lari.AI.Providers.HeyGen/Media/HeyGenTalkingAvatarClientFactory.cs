using Lari.AI.Core.Shared.Errors;
using Lari.AI.Core.Generation.Download;
using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.HeyGen.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.HeyGen.Media;

/// <summary>Builds the HeyGen client from the tenant's module parameters.</summary>
public sealed class HeyGenTalkingAvatarClientFactory(
    IHttpClientFactory httpClientFactory,
    IOptions<HeyGenOptions>? hostOptions = null) : ITalkingAvatarGenerationClientFactory
{
    /// <inheritdoc />
    public string ModuleName => HeyGenMediaServiceExtensions.ModuleName;

    /// <inheritdoc />
    /// <remarks>
    /// Throws a <see cref="LariException"/> of category <see cref="LariErrorCategory.InvalidRequest"/> that names the parameter when <c>ApiKey</c> is missing. The tenant parameters are read into
    /// <see cref="HeyGenOptions"/> with the defaults of that class; the download host list is the host operator list narrowed by
    /// the tenant value.
    /// </remarks>
    public ITalkingAvatarGenerationClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
    {
        var options = BuildOptions(config, hostOptions?.Value.DownloadHostAllowlist);

        return new HeyGenTalkingAvatarClient(options, httpClientFactory.CreateClient(HeyGenMediaServiceExtensions.HttpClientName));
    }

    /// <summary>
    /// Builds the options of one tenant. <paramref name="operatorHosts"/> is the host-configured download allowlist; the
    /// tenant <c>DownloadHostAllowlist</c> can only narrow it.
    /// </summary>
    internal static HeyGenOptions BuildOptions(IReadOnlyDictionary<string, string> config, IReadOnlyList<string>? operatorHosts = null)
        => new()
        {
            ApiKey = ModuleConfigReader.Required(config, "ApiKey"),
            BaseUrl = ModuleConfigReader.Value(config, "BaseUrl", HeyGenOptions.DefaultBaseUrl),
            Mode = ModuleConfigReader.Value(config, "Mode", "image"),
            Resolution = ModuleConfigReader.Value(config, "Resolution", "720p"),
            AspectRatio = ModuleConfigReader.Value(config, "AspectRatio", "9:16"),
            Fit = ModuleConfigReader.Value(config, "Fit", "cover"),
            Engine = ModuleConfigReader.Value(config, "Engine", string.Empty),
            Expressiveness = ModuleConfigReader.Value(config, "Expressiveness", string.Empty),
            DefaultVoiceId = ModuleConfigReader.Value(config, "DefaultVoiceId", string.Empty),
            PollIntervalSeconds = ModuleConfigReader.Positive(config, "PollIntervalSeconds", 5),
            MaxPollAttempts = ModuleConfigReader.Positive(config, "MaxPollAttempts", 240),
            TimeoutSeconds = ModuleConfigReader.Positive(config, "TimeoutSeconds", 1800),
            MaxRetryAfterSeconds = ModuleConfigReader.Positive(config, "MaxRetryAfterSeconds", 60),
            MaxDurationSeconds = ModuleConfigReader.Positive(config, "MaxDurationSeconds", 180),
            PreferAssetUpload = ModuleConfigReader.Flag(config, "PreferAssetUpload", true),
            EnablePersistentAvatars = ModuleConfigReader.Flag(config, "EnablePersistentAvatars", false),
            DownloadHostAllowlist = SafeMediaHostPolicy.Narrow(
                operatorHosts ?? HeyGenOptions.DefaultDownloadHostAllowlist,
                ModuleConfigReader.List(config, "DownloadHostAllowlist", [])),
            MaxDownloadBytes = ModuleConfigReader.PositiveLong(config, "MaxDownloadBytes", HeyGenOptions.DefaultMaxDownloadBytes)
        };
}
