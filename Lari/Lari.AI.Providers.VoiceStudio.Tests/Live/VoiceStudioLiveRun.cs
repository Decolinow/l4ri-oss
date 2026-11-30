using Lari.AI.Core.Generation.Ports;
using Lari.AI.Providers.VoiceStudio.Configuration;
using Lari.AI.Providers.VoiceStudio.Speech;
using Lari.AI.Providers.VoiceStudio.VoiceCloning;
using Lari.AI.Testing.Http;
using Microsoft.Extensions.Options;

namespace Lari.AI.Providers.VoiceStudio.Tests.Live;

/// <summary>The environment variables of the opt-in VoiceStudio live suite.</summary>
internal static class VoiceStudioLiveVariables
{
    public static readonly string Enable = LiveContractSettings.EnableVariable("voicestudio");
    public static readonly string ApiKey = LiveContractSettings.ApiKeyVariable("voicestudio");
    public static readonly string MaxSeconds = LiveContractSettings.MaxSecondsVariable("voicestudio");
    public const string BaseUrl = "LARI_TEST_LIVE_VOICESTUDIO_BASE_URL";
    public const string ProfileId = "LARI_TEST_LIVE_VOICESTUDIO_PROFILE_ID";
    public const string ModelId = "LARI_TEST_LIVE_VOICESTUDIO_MODEL_ID";
    public const string ReferenceFile = "LARI_TEST_LIVE_VOICESTUDIO_REFERENCE_FILE";
    public const string AllowClone = "LARI_TEST_LIVE_VOICESTUDIO_ALLOW_CLONE";
}

/// <summary>An <see cref="IHttpClientFactory"/> that hands out one plain client, so the factories run their real path.</summary>
internal sealed class PlainHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
{
    public HttpClient CreateClient(string name)
        => new(handler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan };
}

/// <summary>
/// One run of the VoiceStudio live scenarios against a local service. The settings come from environment variables
/// read through <c>readVariable</c>, so the same scenarios run against the operator's service (live) and against a
/// fake HTTP handler (dry run). The service is local and costs nothing, so there is no cost cap; the API key is
/// optional and is never put in a message.
/// </summary>
internal sealed class VoiceStudioLiveRun
{
    public const long MaxAudioBytes = 5 * 1024 * 1024;

    private readonly Func<string, string?> _read;
    private readonly IHttpClientFactory _httpClientFactory;

    public VoiceStudioLiveRun(Func<string, string?> readVariable, IHttpClientFactory httpClientFactory)
    {
        _read = readVariable;
        _httpClientFactory = httpClientFactory;
        Settings = LiveContractSettings.Load("voicestudio", readVariable);
    }

    public LiveContractSettings Settings { get; }

    /// <summary>The service address, <c>http://localhost:3900</c> unless overridden.</summary>
    public string BaseUrl => Value(VoiceStudioLiveVariables.BaseUrl) ?? "http://localhost:3900";

    public string? ProfileId => Value(VoiceStudioLiveVariables.ProfileId);

    public string? ReferenceFile => Value(VoiceStudioLiveVariables.ReferenceFile);

    public bool CloneAllowed => _read(VoiceStudioLiveVariables.AllowClone) == "1";

    /// <summary>Why the live scenarios must be skipped, or null when they may run.</summary>
    public string? SkipReason => Settings.Enabled
        ? null
        : $"Live contract test is opt-in: set {VoiceStudioLiveVariables.Enable}=1 (and {VoiceStudioLiveVariables.BaseUrl} when the service is not at http://localhost:3900).";

    public ISpeechSynthesisClient CreateSpeechClient()
        => new VoiceStudioSpeechSynthesisClientFactory(_httpClientFactory, Policy()).CreateClient("voicestudio", Config());

    public IVoiceCloningClient CreateCloningClient()
        => new VoiceStudioVoiceCloningClientFactory(_httpClientFactory, Policy()).CreateClient("voicestudio", Config());

    /// <summary>
    /// The operator policy of this run: the host of <see cref="BaseUrl"/> is the one listed host, and plain http is
    /// accepted only because the operator chose an http address (the adapter still requires a loopback host for it).
    /// Running the suite is the operator's opt-in, the same one the host makes in <c>Lari:Providers:VoiceStudio</c>.
    /// </summary>
    private IOptions<VoiceStudioHostPolicy> Policy()
    {
        var policy = new VoiceStudioHostPolicy();
        if (Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri))
        {
            policy.AllowedBaseHosts = [uri.IdnHost];
            policy.AllowInsecureLoopback = uri.Scheme == Uri.UriSchemeHttp;
        }

        return Options.Create(policy);
    }

    private Dictionary<string, string> Config()
    {
        var config = new Dictionary<string, string>
        {
            ["BaseUrl"] = BaseUrl,
            ["OutputFormat"] = "wav",
            ["TimeoutSeconds"] = ((int)Settings.MaxDuration.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["MaxResponseBytes"] = MaxAudioBytes.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        if (Value(VoiceStudioLiveVariables.ApiKey) is { } key)
        {
            config["ApiKey"] = key;
        }

        if (Value(VoiceStudioLiveVariables.ModelId) is { } model)
        {
            config["ModelId"] = model;
        }

        return config;
    }

    private string? Value(string name)
        => _read(name) is { } value && !string.IsNullOrWhiteSpace(value) ? value.Trim() : null;
}
