namespace Lari.AI.Runtime.Agents.Execution.Cli;

/// <summary>How a Claude Code connection to the Anthropic API or a gateway presents its credential.</summary>
public enum CliCredentialScheme
{
    /// <summary><c>ANTHROPIC_API_KEY</c>, sent as <c>X-Api-Key</c>.</summary>
    ApiKey = 0,

    /// <summary><c>ANTHROPIC_AUTH_TOKEN</c>, sent as <c>Authorization: Bearer</c> (a gateway or proxy that issues tokens).</summary>
    BearerToken = 1
}

/// <summary>
/// The environment a Claude Code attempt gets for one connection, as typed settings
/// (<c>Runtime:CliAgents:Profiles:N:Connections:M:ClaudeCode</c>). The host operator sets all of it; a tenant can change only
/// the names listed in <see cref="TenantOverridable"/> (see <see cref="ClaudeCodeEnvironment.TenantSafeSettings"/>), through the
/// <c>claude-code</c> module parameters. Which provider the CLI talks to is the connection's <c>Provider</c>: <c>anthropic</c>
/// (the Anthropic API, or a gateway when <c>BaseUrl</c> is set), <c>amazon-bedrock</c> or <c>vertex-ai</c>. Secret values are not
/// part of this class: the Bedrock API key or the Anthropic key is the connection's <c>ApiKey</c>, and the AWS access keys and
/// custom headers are the <c>Secret*</c> properties, which belong in user secrets, a secret store or an environment variable.
/// </summary>
public sealed class CliClaudeCodeSettings
{
    // ---- Amazon Bedrock -------------------------------------------------------------------------------------------

    /// <summary>AWS Region (<c>AWS_REGION</c>). Required for <c>amazon-bedrock</c>: the attempt's home is private, so the CLI cannot read it from a profile.</summary>
    public string? AwsRegion { get; set; }

    /// <summary>Named profile (<c>AWS_PROFILE</c>). Needs <see cref="AwsSharedCredentialsFile"/> or <see cref="AwsConfigFile"/>.</summary>
    public string? AwsProfile { get; set; }

    /// <summary>Absolute path of a shared credentials file on the host (<c>AWS_SHARED_CREDENTIALS_FILE</c>).</summary>
    public string? AwsSharedCredentialsFile { get; set; }

    /// <summary>Absolute path of a shared config file on the host (<c>AWS_CONFIG_FILE</c>).</summary>
    public string? AwsConfigFile { get; set; }

    /// <summary>Secret: <c>AWS_ACCESS_KEY_ID</c>. Needs <see cref="SecretAccessKey"/>.</summary>
    public string? AccessKeyId { get; set; }

    /// <summary>Secret: <c>AWS_SECRET_ACCESS_KEY</c>.</summary>
    public string? SecretAccessKey { get; set; }

    /// <summary>Secret: <c>AWS_SESSION_TOKEN</c>. Needs the access key pair.</summary>
    public string? SessionToken { get; set; }

    /// <summary>Cross-region inference profile prefix tried first (<c>ANTHROPIC_BEDROCK_REGION_PREFIX</c>): <c>us</c>, <c>eu</c>, <c>apac</c>, <c>jp</c>, <c>au</c> or <c>global</c>.</summary>
    public string? BedrockRegionPrefix { get; set; }

    /// <summary>Bedrock service tier (<c>ANTHROPIC_BEDROCK_SERVICE_TIER</c>): <c>default</c>, <c>flex</c> or <c>priority</c>.</summary>
    public string? BedrockServiceTier { get; set; }

    /// <summary>Region of the Haiku-class model (<c>ANTHROPIC_SMALL_FAST_MODEL_AWS_REGION</c>); only effective with <see cref="HaikuModel"/>.</summary>
    public string? SmallFastModelRegion { get; set; }

    // ---- Google Vertex AI -----------------------------------------------------------------------------------------

    /// <summary>GCP project (<c>ANTHROPIC_VERTEX_PROJECT_ID</c>). Required for <c>vertex-ai</c>.</summary>
    public string? VertexProjectId { get; set; }

    /// <summary><c>CLOUD_ML_REGION</c>: <c>global</c>, a multi-region location (<c>us</c>, <c>eu</c>) or a region such as <c>us-east5</c>. Required for <c>vertex-ai</c>.</summary>
    public string? VertexRegion { get; set; }

    /// <summary>
    /// Per-model region (<c>VERTEX_REGION_CLAUDE_*</c>) for models that do not run on <see cref="VertexRegion"/> when it is
    /// <c>global</c>. The key is the part after the prefix, for example <c>HAIKU_4_5</c> or <c>4_6_SONNET</c>.
    /// </summary>
    public Dictionary<string, string> VertexRegionOverrides { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Absolute path of a service account or workload identity file on the host (<c>GOOGLE_APPLICATION_CREDENTIALS</c>).</summary>
    public string? GoogleApplicationCredentials { get; set; }

    // ---- Gateway ----------------------------------------------------------------------------------------------------

    /// <summary>Skips the cloud authentication of the CLI (<c>CLAUDE_CODE_SKIP_BEDROCK_AUTH</c> or <c>CLAUDE_CODE_SKIP_VERTEX_AUTH</c>) for a gateway that injects the credential. Needs the connection's <c>BaseUrl</c>.</summary>
    public bool SkipCloudAuth { get; set; }

    /// <summary>For the <c>anthropic</c> provider: send the connection's key as an API key (default) or as a bearer token (a gateway that issues tokens).</summary>
    public CliCredentialScheme CredentialScheme { get; set; } = CliCredentialScheme.ApiKey;

    /// <summary>Secret: extra request headers, <c>Name: Value</c> lines (<c>ANTHROPIC_CUSTOM_HEADERS</c>), for example a Bedrock guardrail. Host only.</summary>
    public string? SecretCustomHeaders { get; set; }

    // ---- Models -----------------------------------------------------------------------------------------------------

    /// <summary><c>ANTHROPIC_DEFAULT_OPUS_MODEL</c>: what the <c>opus</c> alias means to the CLI (a model id valid for the provider).</summary>
    public string? OpusModel { get; set; }

    /// <summary><c>ANTHROPIC_DEFAULT_SONNET_MODEL</c>.</summary>
    public string? SonnetModel { get; set; }

    /// <summary><c>ANTHROPIC_DEFAULT_HAIKU_MODEL</c>: also the model of the CLI's background tasks on Bedrock and Vertex.</summary>
    public string? HaikuModel { get; set; }

    /// <summary><c>CLAUDE_CODE_SUBAGENT_MODEL</c>: the default model of sub-agents.</summary>
    public string? SubagentModel { get; set; }

    // ---- Caching, thinking, output ----------------------------------------------------------------------------------

    /// <summary><c>DISABLE_PROMPT_CACHING=1</c>. Caching stays on unless this is set; the CLI turns it on by itself.</summary>
    public bool DisablePromptCaching { get; set; }

    /// <summary><c>DISABLE_PROMPT_CACHING_HAIKU=1</c>.</summary>
    public bool DisablePromptCachingHaiku { get; set; }

    /// <summary><c>DISABLE_PROMPT_CACHING_SONNET=1</c>.</summary>
    public bool DisablePromptCachingSonnet { get; set; }

    /// <summary><c>DISABLE_PROMPT_CACHING_OPUS=1</c>.</summary>
    public bool DisablePromptCachingOpus { get; set; }

    /// <summary><c>CLAUDE_CODE_PROMPT_CACHE_TTL</c>: <c>5m</c> or <c>1h</c> (one-hour writes cost more).</summary>
    public string? PromptCacheTtl { get; set; }

    /// <summary><c>MAX_THINKING_TOKENS</c>: a fixed budget (1024 or more), or 0 to turn extended thinking off.</summary>
    public int? MaxThinkingTokens { get; set; }

    /// <summary><c>CLAUDE_CODE_EFFORT_LEVEL</c>: <c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>. An agent's reasoning effort sets it when <c>EffortLevel</c> is tenant-overridable.</summary>
    public string? EffortLevel { get; set; }

    /// <summary><c>CLAUDE_CODE_DISABLE_ADAPTIVE_THINKING=1</c>: use the fixed <see cref="MaxThinkingTokens"/> budget on Opus 4.6 and Sonnet 4.6 (no effect on later models).</summary>
    public bool DisableAdaptiveThinking { get; set; }

    /// <summary><c>CLAUDE_CODE_MAX_OUTPUT_TOKENS</c>. For a tenant or an agent it is also capped by this host value when it is set.</summary>
    public int? MaxOutputTokens { get; set; }

    // ---- Policy -----------------------------------------------------------------------------------------------------

    /// <summary>
    /// Names of the host process variables that are passed to the attempt unchanged (workload identity, a proxy, a CA bundle):
    /// only names in <see cref="ClaudeCodeEnvironment.InheritableNames"/> for the provider are accepted, and a variable the host
    /// does not have is skipped. Nothing else of the host environment is inherited.
    /// </summary>
    public List<string> InheritEnvironment { get; set; } = [];

    /// <summary>
    /// Settings a tenant may change through the <c>claude-code</c> module parameters, chosen from
    /// <see cref="ClaudeCodeEnvironment.TenantSafeSettings"/>. Empty (default): no tenant can change anything.
    /// </summary>
    public List<string> TenantOverridable { get; set; } = [];
}
