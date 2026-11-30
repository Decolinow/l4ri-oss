namespace Lari.AI.Providers.Amazon.Configuration;

/// <summary>Settings of one Amazon Bedrock module (<c>amazon</c>). For tenant modules they come from the module parameters of the same names; the host default is read from <c>Modules:amazon:*</c> and some <c>AWS_*</c> environment variables.</summary>
public class BedrockOptions
{
    /// <summary>AWS Region system name (parameter <c>Region</c>). Default <c>us-east-1</c>; required.</summary>
    public string Region { get; set; } = "us-east-1";
    /// <summary>Default chat model id or inference-profile id (parameter <c>ModelId</c>). Default <c>global.amazon.nova-2-lite-v1:0</c>; required.</summary>
    public string ModelId { get; set; } = "global.amazon.nova-2-lite-v1:0";
    /// <summary>Embedding model id (parameter <c>EmbedModel</c>). Default <c>amazon.titan-embed-text-v2:0</c>.</summary>
    public string EmbedModel { get; set; } = "amazon.titan-embed-text-v2:0";
    /// <summary>AWS access key id (parameter <c>AccessKey</c>); must be paired with <see cref="SecretKey"/>. When unset, credentials come from <see cref="ProfileName"/> or the default AWS chain.</summary>
    public string? AccessKey { get; set; }
    /// <summary>AWS secret access key (parameter <c>SecretKey</c>); must be paired with <see cref="AccessKey"/>.</summary>
    public string? SecretKey { get; set; }
    /// <summary>Session token of temporary credentials (parameter <c>SessionToken</c>); requires <see cref="AccessKey"/> and <see cref="SecretKey"/>.</summary>
    public string? SessionToken { get; set; }

    /// <summary>AWS shared profile name used to resolve credentials.</summary>
    public string? ProfileName { get; set; }

    /// <summary>Maximum retry attempts; <c>null</c> leaves the AWS SDK default.</summary>
    public int? MaxRetries { get; set; }

    /// <summary>Per-request timeout; <c>null</c> leaves the AWS SDK default.</summary>
    public TimeSpan? Timeout { get; set; }

    /// <summary>Overrides the SDK-computed service endpoint (e.g. a proxy or VPC endpoint).</summary>
    public string? EndpointOverride { get; set; }

    /// <summary>Bedrock guardrail identifier; must be paired with <see cref="GuardrailVersion"/>.</summary>
    public string? GuardrailId { get; set; }

    /// <summary>Bedrock guardrail version ("DRAFT" or a numeric version).</summary>
    public string? GuardrailVersion { get; set; }

    /// <summary>
    /// Amazon Bedrock API key (bearer token). When set, requests are authenticated with it instead of AWS credentials, so
    /// no access key, profile or role is resolved. Keep it in a secret, never in a file that is committed.
    /// </summary>
    public string? ApiKey { get; set; }

    /// <summary>
    /// Adds <c>cachePoint</c> checkpoints to the system prompt, the last tool (<see cref="CacheTools"/>) and the end of the
    /// conversation (<see cref="CacheConversation"/>) for models that support them. Off by default because cache writes
    /// cost more than ordinary input tokens.
    /// </summary>
    public bool PromptCaching { get; set; }

    /// <summary>Checkpoint lifetime: <c>5m</c> (default, no ttl field is sent) or <c>1h</c> (only sent for models that list it).</summary>
    public string CacheTtl { get; set; } = "5m";

    /// <summary>Put a checkpoint after the last tool definition (Claude only).</summary>
    public bool CacheTools { get; set; } = true;

    /// <summary>Put a checkpoint at the end of the last message, so a growing conversation is read from the cache.</summary>
    public bool CacheConversation { get; set; } = true;

    /// <summary>
    /// <c>Auto</c> picks the reasoning request shape from the model id; <c>Adaptive</c> or <c>Budget</c> force one for an id
    /// the rule table does not know (an application inference profile ARN); <c>None</c> never sends a reasoning field.
    /// </summary>
    public string ReasoningStyle { get; set; } = "Auto";

    /// <summary><c>low</c>, <c>medium</c>, <c>high</c>, <c>xhigh</c> or <c>max</c>, sent when the agent sets no reasoning and the model lists the level. Empty keeps the model default.</summary>
    public string DefaultEffort { get; set; } = string.Empty;

    /// <summary>Adds the <c>interleaved-thinking-2025-05-14</c> beta value so a budget-style thinking model can think between tool calls. Adaptive models always do.</summary>
    public bool InterleavedThinking { get; set; }

    /// <summary>Extra <c>anthropic_beta</c> values (comma-separated), for example <c>context-1m-2025-08-07</c>.</summary>
    public string? AnthropicBeta { get; set; }

    /// <summary>What to do when a required tool call is requested together with thinking, which Claude rejects: <c>Fail</c> (default) or <c>Auto</c>.</summary>
    public string ForcedToolChoicePolicy { get; set; } = "Fail";

    /// <summary><c>default</c>, <c>flex</c>, <c>priority</c> or <c>reserved</c>; empty leaves the account default (standard).</summary>
    public string? ServiceTier { get; set; }

    /// <summary><c>standard</c> or <c>optimized</c> (latency-optimized inference, where the model supports it); empty leaves the default.</summary>
    public string? Latency { get; set; }

    /// <summary><c>enabled</c>, <c>enabled_full</c> or <c>disabled</c>: whether the response carries the guardrail trace.</summary>
    public string? GuardrailTrace { get; set; }

    /// <summary><c>sync</c> or <c>async</c>: how a streaming response is scanned by the guardrail.</summary>
    public string? GuardrailStreamProcessingMode { get; set; }

    /// <summary><c>Standard</c> (default) or <c>Adaptive</c>: the AWS SDK retry strategy, which decides how a throttled call backs off.</summary>
    public string RetryMode { get; set; } = "Standard";

    /// <summary>Lists system-defined inference profiles (<c>us.</c>, <c>eu.</c>, <c>global.</c>, ...) in the model catalog.</summary>
    public bool IncludeInferenceProfiles { get; set; } = true;
}
