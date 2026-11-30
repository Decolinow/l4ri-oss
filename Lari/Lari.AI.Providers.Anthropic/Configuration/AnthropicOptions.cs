namespace Lari.AI.Providers.Anthropic.Configuration;

/// <summary>Configuration for the direct Anthropic Messages API.</summary>
public sealed class AnthropicOptions
{
    /// <summary>Default API base URL: <c>https://api.anthropic.com</c>.</summary>
    public const string DefaultBaseUrl = "https://api.anthropic.com";
    /// <summary>Default Messages API version: <c>2026-10-21</c>.</summary>
    public const string DefaultApiVersion = "2026-10-21";
    /// <summary>Legacy API version <c>2023-06-01</c>, the one that still accepts <c>temperature</c>, <c>top_p</c> and <c>top_k</c>.</summary>
    public const string LegacySamplingApiVersion = "2023-06-01";

    /// <summary>API key sent in the <c>x-api-key</c> header (parameter <c>ApiKey</c>, required). Empty by default.</summary>
    public string ApiKey { get; set; } = string.Empty;

    /// <summary>
    /// The model of the module's pre-filled configuration: Claude Haiku 5.5, the cheapest current generally available
    /// Claude model ($0.10 input and $0.50 output per million tokens for prompts up to 100,000 tokens, tool use and
    /// streaming included; platform.claude.com/docs/en/about-claude/pricing, verified 2026-11-25).
    /// </summary>
    public const string DefaultModel = "claude-haiku-5-5";

    /// <summary>Model used when the request names none (parameter <c>Model</c>). Default <see cref="DefaultModel"/>.</summary>
    public string Model { get; set; } = DefaultModel;

    /// <summary>API base URL (parameter <c>BaseUrl</c>), with or without a trailing <c>/v1</c>. Default <see cref="DefaultBaseUrl"/>; must be https unless <see cref="AllowInsecureLoopback"/> applies.</summary>
    public string BaseUrl { get; set; } = DefaultBaseUrl;

    /// <summary>
    /// Lets an <c>http</c> base URL through when its host is loopback (<c>localhost</c>, <c>*.localhost</c> or a loopback
    /// IP literal). Any other <c>http</c> URL is rejected. Set by the factory from the operator policy; a host that builds
    /// the client in code sets it itself.
    /// </summary>
    public bool AllowInsecureLoopback { get; set; }

    /// <summary>
    /// Anthropic Messages API version. The current version removes temperature,
    /// top_p, and top_k; use the legacy version only for integrations that still
    /// depend on those sampling parameters.
    /// </summary>
    public string ApiVersion { get; set; } = DefaultApiVersion;

    /// <summary>Optional workspace selector for API keys that can access multiple workspaces.</summary>
    public string? WorkspaceId { get; set; }

    /// <summary>Default <see cref="MaxOutputTokens"/>: 4096.</summary>
    public const int DefaultMaxOutputTokens = 4096;

    /// <summary>
    /// Output ceiling when the caller sets none. Thinking tokens count against it on models that think by
    /// default, so very small values can end a turn before any text.
    /// </summary>
    public int MaxOutputTokens { get; set; } = DefaultMaxOutputTokens;

    /// <summary>
    /// Effort (<c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c>, <c>max</c>) sent when the caller sets no
    /// reasoning and the model lists the level. Empty means the API default.
    /// </summary>
    public string DefaultEffort { get; set; } = string.Empty;

    /// <summary>
    /// When true, requests ask Anthropic to cache the prompt prefix; <see cref="CacheMode"/> chooses where the breakpoints go and
    /// <see cref="CacheTtl"/> how long an entry lives. Off by default because cache writes cost more than ordinary input tokens.
    /// Has no effect when <see cref="CacheControlSupported"/> is false.
    /// </summary>
    public bool PromptCaching { get; set; }

    /// <summary>
    /// Diagnostic, off by default: every request logs one information line of SHA-256 hashes and lengths of its tools, system,
    /// messages and blocks (never content), so two requests that should share a cached prefix can be compared. Set by the factory
    /// from the <c>Lari:Diagnostics:AnthropicRequestFingerprints</c> configuration key.
    /// </summary>
    public bool LogRequestFingerprints { get; set; }

    /// <summary>Cache lifetime when <see cref="PromptCaching"/> is on (default five minutes).</summary>
    public AnthropicCacheTtl CacheTtl { get; set; } = AnthropicCacheTtl.FiveMinutes;

    /// <summary>
    /// <see cref="AnthropicCacheMode.Automatic"/> (default) sends a top-level cache_control;
    /// <see cref="AnthropicCacheMode.Explicit"/> places breakpoints on the system prompt, optionally the last tool
    /// and messages that ask for one.
    /// </summary>
    public AnthropicCacheMode CacheMode { get; set; } = AnthropicCacheMode.Automatic;

    /// <summary>
    /// False for a gateway that rejects cache_control (Bedrock-like endpoints answer 400): the field is then
    /// omitted even with <see cref="PromptCaching"/> on.
    /// </summary>
    public bool CacheControlSupported { get; set; } = true;

    /// <summary>In explicit mode, also put a breakpoint on the last tool definition.</summary>
    public bool CacheTools { get; set; }

    /// <summary>
    /// What to do when the caller requires a tool call but the model rejects forced tool choice:
    /// fail locally (default) or fall back to automatic tool choice.
    /// </summary>
    public AnthropicForcedToolChoicePolicy ForcedToolChoicePolicy { get; set; } = AnthropicForcedToolChoicePolicy.Fail;

    /// <summary>
    /// Legacy manual-thinking budget (at least 1024 and below max_tokens).
    /// Prefer ChatOptions.Reasoning for adaptive thinking on current models.
    /// </summary>
    public int? ThinkingBudgetTokens { get; set; }

    /// <summary>
    /// When false (default), deprecated models are hidden from the model list. A configured
    /// <see cref="Model"/> that is deprecated stays usable and is always listed.
    /// </summary>
    public bool IncludeDeprecatedModels { get; set; }

    /// <summary>Minutes the model list is cached per credential (default 10, 0 disables).</summary>
    public int ModelCatalogCacheMinutes { get; set; } = 10;

    /// <summary>
    /// Seconds without a received line (ping events count) after which a stream is abandoned
    /// (default 120, 0 disables). The 10-minute HTTP timeout only covers the time to the response headers.
    /// </summary>
    public int StreamIdleTimeoutSeconds { get; set; } = 120;

    /// <summary>Retries of a transient failure (0 to 5, default 2; 0 disables).</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Base of the full-jitter exponential backoff, in milliseconds (default 1000).</summary>
    public int RetryBaseDelayMs { get; set; } = 1000;

    /// <summary>Upper bound of the backoff delay, in milliseconds (default 30000).</summary>
    public int RetryMaxDelayMs { get; set; } = 30000;

    /// <summary>A <c>retry-after</c> above this many seconds ends the retries (default 60).</summary>
    public int MaxRetryAfterSeconds { get; set; } = 60;
}

/// <summary>Prompt cache lifetime.</summary>
public enum AnthropicCacheTtl
{
    /// <summary>Five minutes (default, no ttl field is sent).</summary>
    FiveMinutes,

    /// <summary>One hour (cache writes cost twice the input price).</summary>
    OneHour
}

/// <summary>How cache breakpoints are placed.</summary>
public enum AnthropicCacheMode
{
    /// <summary>A top-level cache_control; the API places the breakpoint.</summary>
    Automatic,

    /// <summary>Breakpoints on the system prompt, optionally the last tool and flagged messages (at most four).</summary>
    Explicit
}

/// <summary>Behavior for a required tool call on a model that rejects forced tool choice.</summary>
public enum AnthropicForcedToolChoicePolicy
{
    /// <summary>Throw an invalid-request error before any request is sent.</summary>
    Fail,

    /// <summary>Send automatic tool choice instead and flag the response.</summary>
    Auto
}
