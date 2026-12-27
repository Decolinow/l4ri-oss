namespace Lari.AI.Core.Providers.Ports;

/// <summary>
/// Says, before an agent runs, whether a model provider will take its sampling settings (temperature, top P, top K). A provider that
/// cannot send them leaves them out instead of failing; this lets a host tell the person who saves the agent.
/// </summary>
public interface ISamplingParameterAdvisor
{
    /// <summary>The model provider module the advice is about, for example <c>anthropic</c>.</summary>
    string ModuleName { get; }

    /// <summary>
    /// Why the sampling settings would be left out, as the end of a sentence ("... because <i>reason</i>"); null when they are sent.
    /// </summary>
    /// <param name="modelId">The model of the agent; empty for the provider's default model.</param>
    /// <param name="providerValues">The provider's effective module values for the tenant.</param>
    /// <param name="reasoningRequested">True when the agent asks the model to reason.</param>
    string? SamplingRefusal(string modelId, IReadOnlyDictionary<string, string> providerValues, bool reasoningRequested);
}
