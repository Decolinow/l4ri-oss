using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Amazon.Chat;
using Lari.AI.Providers.Amazon.Configuration;
using Lari.AI.Providers.Amazon.Embeddings;
using Lari.AI.Providers.Amazon.Pricing;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the Amazon Bedrock chat, embedding and pricing modules.</summary>
public static class BedrockServiceExtensions
{
    /// <summary>
    /// Registers AWS Bedrock with an eagerly-supplied configuration — see
    /// the matching remarks on
    /// <c>OpenRouterServiceExtensions.AddOpenRouter</c> for why the
    /// parameterless <see cref="AddBedrockChatClient(IServiceCollection)"/>
    /// overload is preferred for a tenant-aware host.
    /// </summary>
    public static IServiceCollection AddBedrockChatClient(
        this IServiceCollection services,
        Action<BedrockOptions> configure)
    {
        services.AddBedrockChatClient();
        services.PostConfigure(configure);
        return services;
    }

    /// <summary>
    /// Registers AWS Bedrock with host-config–resolved options and a
    /// default <see cref="BedrockChatClient"/> and embedding generator.
    /// All values are populated from <c>IConfiguration</c> (environment/
    /// appsettings via the <c>Modules__amazon__*</c> convention or legacy
    /// env vars).
    /// </summary>
    public static IServiceCollection AddBedrockChatClient(this IServiceCollection services)
    {
        services.AddBedrockModule();

        services.AddOptions<BedrockHostPolicy>().Configure<IConfiguration>((policy, configuration) =>
        {
            var section = configuration.GetSection(BedrockHostPolicy.ConfigurationSection);
            policy.AllowedEndpointHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedEndpointHosts"],
                section.GetSection("AllowedEndpointHosts").GetChildren().Select(child => child.Value),
                policy.AllowedEndpointHosts);
            policy.AllowHostCredentials = bool.TryParse(section["AllowHostCredentials"], out var allowed) && allowed;
        });

        services.AddOptions<BedrockOptions>()
            .Configure<IConfiguration, IOptions<BedrockHostPolicy>>((options, configuration, hostPolicy) =>
            {
                var region = ReadHostConfig(configuration, "amazon", "Region", "AWS_REGION");
                if (region is not null)
                    options.Region = region;

                var modelId = ReadHostConfig(configuration, "amazon", "ModelId", "AWS_MODEL_ID");
                if (modelId is not null)
                    options.ModelId = modelId;

                var embedModel = ReadHostConfig(configuration, "amazon", "EmbedModel", null);
                if (embedModel is not null)
                    options.EmbedModel = embedModel;

                var accessKey = ReadHostConfig(configuration, "amazon", "AccessKey", "AWS_ACCESS_KEY");
                if (accessKey is not null)
                    options.AccessKey = accessKey;

                var secretKey = ReadHostConfig(configuration, "amazon", "SecretKey", "AWS_SECRET_KEY");
                if (secretKey is not null)
                    options.SecretKey = secretKey;

                var sessionToken = ReadHostConfig(configuration, "amazon", "SessionToken", "AWS_SESSION_TOKEN");
                if (sessionToken is not null)
                    options.SessionToken = sessionToken;

                var profileName = ReadHostConfig(configuration, "amazon", "ProfileName", null);
                if (profileName is not null)
                    options.ProfileName = profileName;

                if (configuration[$"Modules:amazon:MaxRetries"] is { Length: > 0 } rawMaxRetries
                    && int.TryParse(rawMaxRetries, out var maxRetries))
                    options.MaxRetries = maxRetries;

                if (configuration[$"Modules:amazon:Timeout"] is { Length: > 0 } rawTimeout
                    && TimeSpan.TryParse(rawTimeout, out var timeout))
                    options.Timeout = timeout;

                var endpointOverride = ReadHostConfig(configuration, "amazon", "EndpointOverride", null);
                if (endpointOverride is not null)
                {
                    // A host misconfiguration fails when the options are first resolved, naming the host.
                    ProviderEndpointPolicy.ValidateEndpointHost(endpointOverride, hostPolicy.Value.AllowedEndpointHosts, "Bedrock");
                    options.EndpointOverride = endpointOverride;
                }

                var guardrailId = ReadHostConfig(configuration, "amazon", "GuardrailId", null);
                if (guardrailId is not null)
                    options.GuardrailId = guardrailId;

                var guardrailVersion = ReadHostConfig(configuration, "amazon", "GuardrailVersion", null);
                if (guardrailVersion is not null)
                    options.GuardrailVersion = guardrailVersion;

                // Model-specific settings (caching, reasoning, service tier, ...) share one reader with the per-tenant path.
                BedrockOptionsReader.Apply(options, name => name == "ApiKey"
                    ? ReadHostConfig(configuration, "amazon", "ApiKey", "AWS_BEARER_TOKEN_BEDROCK")
                    : configuration[$"Modules:amazon:{name}"]);
            });

        services.AddSingleton<IValidateOptions<BedrockOptions>, BedrockOptionsValidator>();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<BedrockOptions>>().Value);
        services.AddSingleton<BedrockChatClient>();
        services.AddKeyedSingleton<IChatClient>("amazon", (sp, key) => sp.GetRequiredService<BedrockChatClient>());
        services.AddTransient<ILariModelProvider>(sp => sp.GetRequiredService<BedrockChatClient>());
        services.AddKeyedSingleton<IEmbeddingGenerator<string, Embedding<float>>>("amazon", (sp, key) =>
            new BedrockEmbeddingGenerator(sp.GetRequiredService<IOptions<BedrockOptions>>().Value));

        services.AddHttpClient("lari-bedrock-pricing");
        services.AddSingleton<IPricingProvider, BedrockPricingProvider>(sp =>
            new BedrockPricingProvider(
                sp.GetRequiredService<IHttpClientFactory>().CreateClient("lari-bedrock-pricing"),
                sp.GetRequiredService<IOptions<BedrockOptions>>().Value.Region,
                cancellationToken => sp.GetRequiredService<IOptions<BedrockHostPolicy>>().Value.HasIdentity(
                        sp.GetRequiredService<IOptions<BedrockOptions>>().Value, sp.GetRequiredService<IConfiguration>())
                    ? sp.GetRequiredService<BedrockChatClient>().ListPricingModelsAsync(cancellationToken)
                    : Task.FromResult<IReadOnlyList<BedrockPricingModelInfo>>([])));

        return services;
    }

    private static IServiceCollection AddBedrockModule(this IServiceCollection services)
    {
        services.AddSingleton(new ModuleDescriptor(
            "amazon", ModuleCategory.ModelProvider, "AWS Bedrock")
        {
            Parameters =
            [
                new ModuleParameterDefinition("Region", "Region", "AWS region (e.g. us-east-1)", IsRequired: false, IsSecret: false, DefaultValue: "us-east-1") { Type = ModuleParameterType.Enum, AllowedValues = [new("us-east-1"), new("us-east-2"), new("us-west-1"), new("us-west-2"), new("ca-central-1"), new("eu-central-1"), new("eu-west-1"), new("eu-west-2"), new("eu-west-3"), new("eu-north-1"), new("eu-south-1"), new("ap-south-1"), new("ap-northeast-1"), new("ap-northeast-2"), new("ap-southeast-1"), new("ap-southeast-2"), new("sa-east-1")], AllowCustomValue = true, ValidationPattern = @"^[a-z]{2}(-[a-z]+)+-\d$", FormatHint = "a region code such as us-east-1" },
                new ModuleParameterDefinition("ModelId", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: false, IsSecret: false, DefaultValue: "global.amazon.nova-2-lite-v1:0") { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("EmbedModel", "Embedding Model", "Bedrock embedding model identifier", IsRequired: false, IsSecret: false, DefaultValue: "amazon.titan-embed-text-v2:0") { Type = ModuleParameterType.Enum, AllowedValues = [new("amazon.titan-embed-text-v1"), new("amazon.titan-embed-text-v2:0")], AllowCustomValue = true },
                new ModuleParameterDefinition("AccessKey", "Access Key", "AWS access key ID", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("SecretKey", "Secret Key", "AWS secret access key", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("SessionToken", "Session Token", "AWS session token", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("ProfileName", "Profile Name", "AWS shared profile of the host used to resolve credentials. Set by the operator only (Modules:amazon:ProfileName); a tenant cannot choose it.", IsRequired: false, IsSecret: false) { IsReadOnly = true },
                new ModuleParameterDefinition("MaxRetries", "Max Retries", "Maximum AWS SDK retry attempts", IsRequired: false, IsSecret: false) { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 0, Max = 10 },
                new ModuleParameterDefinition("Timeout", "Timeout", "Per-request timeout (TimeSpan)", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.String, ValidationPattern = @"^(\d+\.)?\d{1,2}:\d{2}:\d{2}(\.\d+)?$", FormatHint = "hh:mm:ss" },
                new ModuleParameterDefinition("EndpointOverride", "Endpoint Override", "Override the SDK-computed service endpoint (https, on the host operator list Lari:Providers:Bedrock:AllowedEndpointHosts)", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Url },
                new ModuleParameterDefinition("GuardrailId", "Guardrail ID", "Bedrock guardrail identifier", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("GuardrailVersion", "Guardrail Version", "Bedrock guardrail version (DRAFT or numeric)", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("DRAFT")], AllowCustomValue = true, ValidationPattern = @"^\d+$", FormatHint = "DRAFT or a version number" },
                new ModuleParameterDefinition("GuardrailTrace", "Guardrail trace", "Whether the response carries the guardrail assessment (enabled, enabled_full or disabled). Empty uses the service default.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("enabled"), new("enabled_full"), new("disabled")] },
                new ModuleParameterDefinition("GuardrailStreamProcessingMode", "Guardrail stream mode", "How a streaming response is scanned: sync holds each chunk until it is assessed, async streams at once and assesses in parallel. Empty uses the service default.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.Enum, AllowedValues = [new("sync"), new("async")] },
                new ModuleParameterDefinition("ApiKey", "Bedrock API key", "Amazon Bedrock API key (bearer token). When set, requests use it instead of AWS credentials; do not combine it with an access key or profile.", IsRequired: false, IsSecret: true),
                new ModuleParameterDefinition("PromptCaching", "Prompt caching", "Add cache checkpoints to the system prompt, the last tool and the end of the conversation for models that support them (Claude and Nova). Cache writes cost more than normal input; reads cost much less.", IsRequired: false, IsSecret: false, DefaultValue: "false") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("CacheTtl", "Cache TTL", "Checkpoint lifetime when prompt caching is on: 5m (default) or 1h. The one-hour option is sent only to Claude models that list it (4.5 and later except Sonnet 4.5); others fall back to 5m. One-hour writes cost more.", IsRequired: false, IsSecret: false, DefaultValue: "5m") { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("5m"), new("1h")] },
                new ModuleParameterDefinition("CacheTools", "Cache tools", "Put a checkpoint after the last tool definition (Claude only).", IsRequired: false, IsSecret: false, DefaultValue: "true") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("CacheConversation", "Cache conversation", "Put a checkpoint at the end of the last message so a growing conversation is read from the cache. At most three checkpoints are used (system, tools, conversation); a model allows four.", IsRequired: false, IsSecret: false, DefaultValue: "true") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ReasoningStyle", "Reasoning style", "How the agent's reasoning setting is sent. Auto picks it from the model id (adaptive thinking with an effort level for Claude Opus 4.6 and later, a token budget for older Claude models, nothing for other vendors). Choose Adaptive or Budget for an application inference profile ARN, whose model cannot be read from the id; None never sends a reasoning field.", IsRequired: false, IsSecret: false, DefaultValue: "Auto") { Type = ModuleParameterType.Enum, AllowedValues = [new("Auto"), new("Adaptive"), new("Budget"), new("None")] },
                new ModuleParameterDefinition("DefaultEffort", "Default effort", "Effort (low, medium, high, xhigh, max) sent when the agent sets no reasoning and the model lists the level. Empty keeps the model default (medium on Opus 5.5 and Haiku 5.5, high elsewhere).", IsRequired: false, IsSecret: false) { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("low"), new("medium"), new("high"), new("xhigh"), new("max")] },
                new ModuleParameterDefinition("InterleavedThinking", "Interleaved thinking", "For Claude models that think with a token budget (Claude 4 and 4.5): add the interleaved-thinking beta value so the model can think between tool calls. Adaptive models always do.", IsRequired: false, IsSecret: false, DefaultValue: "false") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("AnthropicBeta", "Anthropic beta values", "Extra anthropic_beta values for Claude models, comma-separated (for example context-1m-2025-08-07 for the 1M-token context beta). Sent as given; an unknown value is rejected by the service.", IsRequired: false, IsSecret: false) { Type = ModuleParameterType.List },
                new ModuleParameterDefinition("ForcedToolChoicePolicy", "Forced tool choice policy", "What to do when a required tool call is requested while thinking is on, which Claude rejects: Fail (default, error before any request) or Auto (fall back to automatic tool choice and flag the response).", IsRequired: false, IsSecret: false, DefaultValue: "Fail") { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("Fail"), new("Auto")] },
                new ModuleParameterDefinition("ServiceTier", "Service tier", "Processing tier: default (standard), flex (cheaper, slower), priority (faster, premium price) or reserved (needs a capacity reservation). Empty uses the account default. Availability varies by model. An agent may choose it: cost is recorded at the price of the tier the response reports (catalog rows for priority and flex; a tier with no price is recorded as unpriced).", IsRequired: false, IsSecret: false) { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("default"), new("flex"), new("priority"), new("reserved")] },
                new ModuleParameterDefinition("Latency", "Latency", "optimized requests latency-optimized inference on models that support it; standard is the default. Empty uses the service default. Set by the operator only (an agent cannot choose it) because latency-optimized inference has its own price that the cost recording does not apply.", IsRequired: false, IsSecret: false) { AgentOverridable = false, Type = ModuleParameterType.Enum, AllowedValues = [new("standard"), new("optimized")] },
                new ModuleParameterDefinition("RetryMode", "Retry mode", "AWS SDK retry strategy for throttled and transient errors: Standard (default, exponential backoff with jitter) or Adaptive (also slows the client down while it is throttled). The number of attempts is Max Retries.", IsRequired: false, IsSecret: false, DefaultValue: "Standard") { Type = ModuleParameterType.Enum, AllowedValues = [new("Standard"), new("Adaptive"), new("Legacy")] },
                new ModuleParameterDefinition("IncludeInferenceProfiles", "Include inference profiles", "List the system-defined inference profiles (us., eu., apac., global. ids) in the model list. Most current Claude models can only be called through one, so keep it on.", IsRequired: false, IsSecret: false, DefaultValue: "true") { Type = ModuleParameterType.Bool }
            ]
        });

        services.AddSingleton<IChatClientFactory, BedrockChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, BedrockEmbeddingGeneratorFactory>();
        return services;
    }

    private static string? ReadHostConfig(IConfiguration configuration, string moduleName, string parameterName, string? legacyKey)
    {
        var value = configuration[$"Modules:{moduleName}:{parameterName}"];
        if (!string.IsNullOrEmpty(value))
            return value;
        return legacyKey is not null ? configuration[legacyKey] : null;
    }
}
