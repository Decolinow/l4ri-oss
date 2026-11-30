using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Domain;
using Lari.AI.Core.Providers.Ports;
using Lari.AI.Providers.Anthropic.Chat;
using Lari.AI.Providers.Anthropic.Configuration;
using Lari.AI.Providers.Anthropic.Models;
using Lari.AI.Providers.Anthropic.Pricing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Microsoft.Extensions.DependencyInjection;

/// <summary>Dependency-injection registration of the Anthropic provider.</summary>
public static class AnthropicServiceExtensions
{
    /// <summary>
    /// Registers the <c>anthropic</c> module: its descriptor and parameters, a named HTTP client with a 10-minute timeout that never follows redirects (so the key cannot reach another host),
    /// the host policy (<c>Lari:Providers:Anthropic</c>), the model-list cache, the chat client factory and the pricing provider.
    /// </summary>
    /// <param name="services">Service collection to extend.</param>
    /// <returns>The same collection.</returns>
    public static IServiceCollection AddAnthropic(this IServiceCollection services)
    {
        // A redirect is never followed, so the x-api-key header cannot be sent to another host.
        services.AddHttpClient(AnthropicChatClientFactory.HttpClientName, client =>
            client.Timeout = TimeSpan.FromMinutes(10))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5)
            });
        services.AddOptions<AnthropicHostPolicy>().Configure<IServiceProvider>((policy, serviceProvider) =>
        {
            if (serviceProvider.GetService<IConfiguration>() is not { } configuration)
            {
                return;
            }

            var section = configuration.GetSection(AnthropicHostPolicy.ConfigurationSection);
            policy.AllowedBaseHosts = ProviderEndpointPolicy.ReadOperatorHosts(
                section["AllowedBaseHosts"],
                section.GetSection("AllowedBaseHosts").GetChildren().Select(child => child.Value),
                policy.AllowedBaseHosts);
            policy.AllowInsecureLoopback = bool.TryParse(section["AllowInsecureLoopback"], out var loopback) && loopback;
        });
        services.TryAddSingleton<AnthropicModelCatalogCache>(_ => new AnthropicModelCatalogCache());
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IChatClientFactory, AnthropicChatClientFactory>());
        services.AddSingleton<AnthropicPricingProvider>(provider =>
            new AnthropicPricingProvider(provider.GetRequiredService<IConfiguration>()));
        services.AddSingleton<IPricingProvider>(provider => provider.GetRequiredService<AnthropicPricingProvider>());
        services.AddSingleton(new ModuleDescriptor("anthropic", ModuleCategory.ModelProvider, "Anthropic")
        {
            Parameters =
            [
                new ModuleParameterDefinition("ApiKey", "API Key", "Anthropic API key", IsRequired: true, IsSecret: true),
                new ModuleParameterDefinition("Model", "Default model", "Default model for this provider. Agents choose their own model and override it; this one is used by features that run without an agent model (reranking, query expansion, entity extraction, context summarization) and by an agent that sets none.", IsRequired: true, IsSecret: false, DefaultValue: AnthropicOptions.DefaultModel) { Type = ModuleParameterType.Enum, OptionsSource = ModuleParameterOptionsSources.ModelCatalog, AllowCustomValue = true },
                new ModuleParameterDefinition("PromptCaching", "Prompt caching", "Enable automatic prompt-prefix caching with Anthropic's five-minute TTL. Cache writes cost more than normal input.", IsRequired: false, IsSecret: false, DefaultValue: "false") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("CacheTtl", "Cache TTL", "Prompt cache lifetime when prompt caching is on: 5m (default) or 1h. One-hour cache writes cost twice the input price.", IsRequired: false, IsSecret: false, DefaultValue: "5m") { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("5m"), new("1h")] },
                new ModuleParameterDefinition("CacheMode", "Cache mode", "Automatic (default, one top-level cache_control) or Explicit (breakpoints on the system prompt, optionally the last tool, and messages flagged with lari.anthropic.cache_breakpoint; at most four).", IsRequired: false, IsSecret: false, DefaultValue: "Automatic") { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("Automatic"), new("Explicit")] },
                new ModuleParameterDefinition("CacheControlSupported", "Cache control supported", "Set false for a gateway or endpoint that rejects cache_control (it answers 400); the field is then omitted even with prompt caching on.", IsRequired: false, IsSecret: false, DefaultValue: "true") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("CacheTools", "Cache tools", "In explicit cache mode, also put a breakpoint on the last tool definition.", IsRequired: false, IsSecret: false, DefaultValue: "false") { AgentOverridable = true, Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ThinkingBudgetTokens", "Legacy thinking budget", "Optional manual thinking budget, for Claude 4.6 and earlier only (at least 1024 and below max tokens); rejected locally for models that do not accept it. Use the agent's adaptive reasoning setting for Claude 4.7 and later and every Claude 5 model.", IsRequired: false, IsSecret: false) { AgentOverridable = true, Type = ModuleParameterType.Int, Min = 1024, Unit = "tokens" },
                new ModuleParameterDefinition("MaxOutputTokens", "Max output tokens", "Output token ceiling when the caller sets none. Thinking tokens count against it on models that think by default (Claude 5), so keep it at 1024 or more.", IsRequired: false, IsSecret: false, DefaultValue: "4096") { Type = ModuleParameterType.Int, Min = 1, Unit = "tokens" },
                new ModuleParameterDefinition("StreamIdleTimeoutSeconds", "Stream idle timeout (s)", "Seconds without a received line (ping events count) after which a stream is abandoned with a retryable error. 0 disables.", IsRequired: false, IsSecret: false, DefaultValue: "120") { Type = ModuleParameterType.Int, Min = 0, Max = 3600, Unit = "seconds" },
                new ModuleParameterDefinition("MaxRetries", "Max retries", "Retries of a transient failure (429 rate limit, 500, 502, 503, 504, 408, 529, connection errors): 0 to 5, 0 disables. A stream is retried only before anything was yielded; spend caps, 4xx errors and redirects are never retried.", IsRequired: false, IsSecret: false, DefaultValue: "2") { AgentOverridable = true, AgentOverrideCeiling = true, Type = ModuleParameterType.Int, Min = 0, Max = 5 },
                new ModuleParameterDefinition("RetryBaseDelayMs", "Retry base delay (ms)", "Base of the full-jitter exponential backoff.", IsRequired: false, IsSecret: false, DefaultValue: "1000") { Type = ModuleParameterType.Int, Min = 0, Max = 600000, Unit = "ms" },
                new ModuleParameterDefinition("RetryMaxDelayMs", "Retry max delay (ms)", "Upper bound of the backoff delay.", IsRequired: false, IsSecret: false, DefaultValue: "30000") { Type = ModuleParameterType.Int, Min = 0, Max = 600000, Unit = "ms" },
                new ModuleParameterDefinition("MaxRetryAfterSeconds", "Max retry-after (s)", "A retry-after header above this many seconds ends the retries and is reported on the error.", IsRequired: false, IsSecret: false, DefaultValue: "60") { Type = ModuleParameterType.Int, Min = 0, Max = 3600, Unit = "seconds" },
                new ModuleParameterDefinition("ForcedToolChoicePolicy", "Forced tool choice policy", "What to do when a required tool call is requested on a model that rejects forced tool choice (Fable 5.x, Mythos 5.x, Opus 5.5, Sonnet 5.5): Fail (default, error before any request) or Auto (fall back to automatic tool choice and flag the response).", IsRequired: false, IsSecret: false, DefaultValue: "Fail") { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("Fail"), new("Auto")] },
                new ModuleParameterDefinition("DefaultEffort", "Default effort", "Optional effort (low, medium, high, xhigh, max) sent when the agent sets no reasoning and the model lists that level. Empty keeps the API default.", IsRequired: false, IsSecret: false) { AgentOverridable = true, Type = ModuleParameterType.Enum, AllowedValues = [new("low"), new("medium"), new("high"), new("xhigh"), new("max")] },
                new ModuleParameterDefinition("IncludeDeprecatedModels", "Include deprecated models", "List models the API marks as deprecated. A configured Model that is deprecated is always listed.", IsRequired: false, IsSecret: false, DefaultValue: "false") { Type = ModuleParameterType.Bool },
                new ModuleParameterDefinition("ModelCatalogCacheMinutes", "Model list cache (minutes)", "Minutes the model list is cached per credential; 0 disables the cache.", IsRequired: false, IsSecret: false, DefaultValue: "10") { Type = ModuleParameterType.Int, Min = 0, Unit = "minutes" },
                new ModuleParameterDefinition("ApiVersion","API version", "Anthropic Messages API version. Current default: 2026-10-21. Set 2023-06-01 only when legacy sampling parameters are required.", IsRequired: false, IsSecret: false, DefaultValue: AnthropicOptions.DefaultApiVersion) { Type = ModuleParameterType.Enum, AllowedValues = [new("2026-10-21"), new("2023-06-01")], AllowCustomValue = true, ValidationPattern = @"^\d{4}-(0[1-9]|1[0-2])-(0[1-9]|[12]\d|3[01])$", FormatHint = "YYYY-MM-DD" },
                new ModuleParameterDefinition("WorkspaceId", "Workspace ID", "Optional Anthropic workspace selector for multi-workspace API keys.", IsRequired: false, IsSecret: false),
                new ModuleParameterDefinition("BaseUrl", "Base URL", "Anthropic API base URL, with or without a trailing /v1 path", IsRequired: false, IsSecret: false, DefaultValue: AnthropicOptions.DefaultBaseUrl) { Type = ModuleParameterType.Url }
            ]
        });
        return services;
    }
}
