using Lari.AI.Core.Modules.Domain;
using Lari.AI.Core.Providers.Ports;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Lari.AI.Providers.LocalEcho;

/// <summary>
/// Opt-in registration of the offline <see cref="LocalEchoChatClient"/>. Nothing here runs unless the host selects the
/// provider by name (<c>DefaultAgent:ChatClientName=local-echo</c>), so a default start has no keyless chat path.
/// </summary>
public static class LocalEchoServiceExtensions
{
    /// <summary>Module name and chat client name of the offline provider.</summary>
    public const string ModuleName = "local-echo";

    /// <summary>
    /// True only when the host opts in explicitly: it pins the DefaultAgent to the offline provider
    /// (<c>DefaultAgent:ChatClientName=local-echo</c>) or sets <c>Lari:Providers:LocalEcho:Enabled=true</c> (the environment
    /// variable <c>Lari__Providers__LocalEcho__Enabled</c>), which makes it available as the last automatic fallback.
    /// </summary>
    public static bool IsSelected(IConfiguration configuration)
        => string.Equals(configuration["DefaultAgent:ChatClientName"]?.Trim(), ModuleName, StringComparison.OrdinalIgnoreCase)
            || bool.TryParse(configuration["Lari:Providers:LocalEcho:Enabled"]?.Trim(), out var enabled) && enabled;

    /// <summary>
    /// Registers the module descriptor and the chat client factory of the offline provider. The module is still
    /// disabled for every tenant until an administrator enables it, like any other provider module.
    /// </summary>
    public static IServiceCollection AddLocalEchoChat(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton(new ModuleDescriptor(
            ModuleName,
            ModuleCategory.ModelProvider,
            "Local echo (offline test provider)",
            "Deterministic chat and hashed-word embeddings without a key or a network connection, for trials and smoke tests. Not a language model.")
        {
            // No required parameter, so the module is never enabled by the host bootstrap: enabling it is an
            // explicit administrator decision.
            Parameters =
            [
                new ModuleParameterDefinition(
                    "Model", "Model", "Model name reported in the run trace.",
                    IsRequired: false, IsSecret: false, DefaultValue: "local-echo-1"),
                new ModuleParameterDefinition(
                    "EmbedModel", "Embedding model", "Offline embedding model: a deterministic hash of the words of a text (lexical, no meaning).",
                    IsRequired: false, IsSecret: false, DefaultValue: LocalEchoEmbeddingGenerator.DefaultModelId)
                {
                    Type = ModuleParameterType.Enum,
                    AllowedValues = [new("local-echo-embed-1")],
                },
                new ModuleParameterDefinition(
                    "EmbedDimensions", "Embedding dimensions", "Size of the offline embedding vectors; a RAG collection must use the same size.",
                    IsRequired: false, IsSecret: false, DefaultValue: "1536")
                {
                    Type = ModuleParameterType.Int,
                    Min = 8,
                    Max = 4096,
                    Unit = "dimensions",
                },
            ],
        });
        services.AddSingleton<IChatClientFactory, LocalEchoChatClientFactory>();
        services.AddSingleton<IEmbeddingGeneratorFactory, LocalEchoEmbeddingGeneratorFactory>();
        return services;
    }
}

internal sealed class LocalEchoChatClientFactory : IChatClientFactory
{
    public string ModuleName => LocalEchoServiceExtensions.ModuleName;

    public IChatClient CreateClient(string moduleName, IReadOnlyDictionary<string, string> config)
        => new LocalEchoChatClient();
}
