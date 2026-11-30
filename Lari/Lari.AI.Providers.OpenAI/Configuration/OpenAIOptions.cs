namespace Lari.AI.Providers.OpenAI.Configuration;

/// <summary>
/// Settings of the <c>openai-media</c> image module. For tenant modules they come from the module parameters (the host values are the fallback for the key and the timeout);
/// the host default is read from <c>Modules:openai-media:*</c> and <c>OPENAI_API_KEY</c>.
/// </summary>
public sealed class OpenAIOptions
{
    /// <summary>Default API base URL: <c>https://api.openai.com/v1</c>.</summary>
    public const string DefaultBaseUrl = "https://api.openai.com/v1";
    /// <summary>Default image model id: <c>gpt-image-2.6-flare</c>.</summary>
    public const string DefaultImageModel = "gpt-image-2.6-flare";

    /// <summary>API key sent as a bearer token (parameter <c>ApiKey</c>, required for tenant modules). Empty by default.</summary>
    public string ApiKey { get; set; } = string.Empty;
    /// <summary>API base URL (parameter <c>BaseUrl</c>), default <see cref="DefaultBaseUrl"/>. For tenant modules it must be https on a host of <see cref="OpenAIImageHostPolicy.AllowedBaseHosts"/>.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;
    /// <summary>Image model used for generation and editing (parameter <c>ImageModel</c>). Default <see cref="DefaultImageModel"/>.</summary>
    public string ImageModel { get; set; } = DefaultImageModel;
    /// <summary>Deadline in seconds of one call, body included (parameter <c>TimeoutSeconds</c>). Default 180; positive and, for tenant modules, at most <see cref="OpenAIImageHostPolicy.MaxTimeoutSeconds"/>.</summary>
    public int TimeoutSeconds { get; set; } = 180;
}
