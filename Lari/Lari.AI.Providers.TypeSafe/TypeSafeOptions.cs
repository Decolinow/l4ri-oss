namespace Lari.AI.Providers.TypeSafe;

/// <summary>Host settings of the TypeSafe adapter (<c>Lari:Providers:TypeSafe</c>).</summary>
public sealed class TypeSafeOptions
{
    /// <summary>The default endpoint; TypeSafe picks the region that processes a request.</summary>
    public const string DefaultBaseUrl = "https://api.typesafe.ai/";

    /// <summary>The endpoint that processes requests in the United States only, at 1.1 times the price.</summary>
    public const string UnitedStatesBaseUrl = "https://api.us.typesafe.ai/";

    /// <summary>The default model: a pinned version, so thresholds do not move when an alias does.</summary>
    public const string DefaultModelId = "jev-1.16.0";

    /// <summary>The bearer key. Read from <c>Lari:Providers:TypeSafe:ApiKey</c> or <c>TYPESAFE_API_KEY</c>.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>The https endpoint. The key and the checked text are sent to it.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>The model.</summary>
    public string ModelId { get; set; } = DefaultModelId;

    /// <summary>USD per million input tokens at the standard rate, used for the cost metric; output tokens are free.</summary>
    public decimal InputPricePerMillionTokens { get; set; } = 0.042m;

    /// <summary>A longer text is sent in pieces of this many characters, which keeps one request within the model's context.</summary>
    public int ChunkCharacters { get; set; } = 24_000;

    /// <summary>The most pieces of one text; a text that needs more fails the check instead of being read in part.</summary>
    public int MaxChunks { get; set; } = 8;
}
